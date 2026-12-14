using System.Text;
using App.StartUp.BlockStorage;
using CSharp_Result;
using Flurl;
using MimeDetective;
using Minio.DataModel.Args;
using Minio.Exceptions;

namespace App.Modules.Common;

public interface IFileRepository
{
  Task<Result<string>> Save(string store, string dir, string name, byte[] content, bool appendExt);
  Task<Result<string>> Save(string store, string dir, string name, string content, bool appendExt);
  Task<Result<string>> Save(string store, string dir, string name, Stream content, bool appendExt);

  // the final key is computed first and handed to `beforePut` (durable cleanup intent);
  // a failed intent aborts the upload
  Task<Result<string>> Save(
    string store,
    string dir,
    string name,
    Stream content,
    bool appendExt,
    Func<string, Task<Result<Unit>>>? beforePut
  );
  Task<Result<string>> Link(string store, string key);
  Task<Result<string>> SignedLink(string store, string key, int seconds);

  // true when the object behind the key exists in the store, false when it is
  // missing (a dangling reference); other storage failures surface as errors
  Task<Result<bool>> Exists(string store, string key);

  // permanently removes the object behind the key (PDPA erasure); idempotent
  // — a missing object or bucket is a success, other failures are errors
  Task<Result<Unit>> Remove(string store, string key);
}

public class FileRepository(IBlockStorageFactory factory, ContentInspector inspector)
  : IFileRepository
{
  private IBlockStorage Store(string key) => factory.Get(key);

  // The exact byte count for PutObject. An unknown size (-1) makes the Minio
  // client size its multipart buffer for the 5 TiB maximum object (~525 MiB
  // per part) and allocate it up front, so every ticket upload asked for a
  // half-gigabyte array — long-running pods near the 1 GiB limit then threw
  // OutOfMemoryException on Complete and bookings parked for manual
  // intervention. Every caller passes a seekable MemoryStream, so the size is
  // always known; -1 stays only as the fallback for a non-seekable stream.
  public static long UploadSize(Stream content) =>
    content.CanSeek ? content.Length - content.Position : -1;

  public Task<Result<string>> Save(
    string store,
    string dir,
    string name,
    byte[] content,
    bool appendExt
  )
  {
    return this.Save(store, dir, name, new MemoryStream(content), appendExt);
  }

  public Task<Result<string>> Save(
    string store,
    string dir,
    string name,
    string content,
    bool appendExt
  )
  {
    return this.Save(
      store,
      dir,
      name,
      new MemoryStream(Encoding.UTF8.GetBytes(content)),
      appendExt
    );
  }

  public Task<Result<string>> Save(
    string store,
    string dir,
    string name,
    Stream content,
    bool appendExt
  ) => this.Save(store, dir, name, content, appendExt, null);

  public async Task<Result<string>> Save(
    string store,
    string dir,
    string name,
    Stream content,
    bool appendExt,
    Func<string, Task<Result<Unit>>>? beforePut
  )
  {
    var s = this.Store(store);
    content.Position = 0;
    var d = inspector.Inspect(content).MaxBy(x => x.Points)?.Definition;

    if (d == null)
      return new FormatException("Unknown file format");
    var mime = d.File.MimeType;
    var ext = d.File.Extensions.FirstOrDefault();
    if (mime == null || ext == null)
      return new FormatException("Unknown file format");
    content.Position = 0;

    var n = Path.Combine(dir, name) + "." + (appendExt ? ext : "");
    if (beforePut is not null)
    {
      var intent = await beforePut(n);
      if (!intent.IsSuccess())
        return intent.FailureOrDefault()!; // no durable intent: nothing is uploaded
    }
    var put = new PutObjectArgs()
      .WithBucket(s.Bucket)
      .WithObject(n)
      .WithStreamData(content)
      .WithContentType(mime)
      .WithObjectSize(UploadSize(content));

    var a = await s.WriteClient.PutObjectAsync(put).ConfigureAwait(false);

    // Verify the object is actually readable before returning its key. A PutObject
    // can report success without the object durably landing (transient storage or
    // proxy anomaly), and if we returned the key regardless the caller would commit
    // a DB reference (e.g. a booking's Ticket) to an object that does not exist —
    // a permanently dangling link that only 404s when fetched. HEAD-ing the exact
    // key we are about to hand back also guards against the returned name diverging
    // from the key we wrote. On failure we fail the Save so the caller aborts and
    // can retry instead of persisting a phantom reference.
    try
    {
      await s
        .WriteClient.StatObjectAsync(
          new StatObjectArgs().WithBucket(s.Bucket).WithObject(a.ObjectName)
        )
        .ConfigureAwait(false);
    }
    catch (Exception e)
    {
      return new ApplicationException(
        $"Object '{a.ObjectName}' in bucket '{s.Bucket}' was uploaded but could not be verified as stored",
        e
      );
    }

    return a.ObjectName;
  }

  public Task<Result<string>> Link(string store, string key)
  {
    var s = this.Store(store);
    var uri = new UriBuilder
    {
      Port = s.Port,
      Host = s.Host,
      Scheme = s.Scheme,
      Path = Url.Combine(s.Bucket, key),
    };
    return Task.FromResult<Result<string>>(uri.Uri.ToString());
  }

  public async Task<Result<string>> SignedLink(string store, string key, int expiry)
  {
    var s = this.Store(store);

    var pgo = new PresignedGetObjectArgs().WithBucket(s.Bucket).WithObject(key).WithExpiry(expiry);
    return await s.ReadClient.PresignedGetObjectAsync(pgo);
  }

  // Same StatObject probe Save uses to verify persistence, exposed as a
  // point query so callers (e.g. the booking ticket-health endpoint) can
  // detect a dangling reference without downloading or serving the object.
  // Only a definitive "object is not there" maps to false; any other failure
  // (auth, network, bucket) is an error, so an outage can never masquerade
  // as a missing ticket.
  public async Task<Result<Unit>> Remove(string store, string key)
  {
    var s = this.Store(store);
    try
    {
      await s
        .WriteClient.RemoveObjectAsync(
          new RemoveObjectArgs().WithBucket(s.Bucket).WithObject(key)
        )
        .ConfigureAwait(false);
      return new Unit();
    }
    catch (ObjectNotFoundException)
    {
      return new Unit();
    }
    catch (BucketNotFoundException)
    {
      return new Unit();
    }
    catch (Exception e)
    {
      return e;
    }
  }

  public async Task<Result<bool>> Exists(string store, string key)
  {
    var s = this.Store(store);
    try
    {
      await s
        .WriteClient.StatObjectAsync(new StatObjectArgs().WithBucket(s.Bucket).WithObject(key))
        .ConfigureAwait(false);
      return true;
    }
    catch (ObjectNotFoundException)
    {
      return false;
    }
    catch (BucketNotFoundException)
    {
      return false;
    }
    catch (Exception e)
    {
      return e;
    }
  }
}
