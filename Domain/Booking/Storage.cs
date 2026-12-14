using CSharp_Result;

namespace Domain.Booking;

public interface IBookingStorage
{
  Task<Result<string>> Save(Stream stream);

  // Stores the object, but first hands the FINAL key to `beforeUpload`, which must make the
  // cleanup intent durable. If it fails, NOTHING is uploaded: an object can never exist
  // without a durable record that can remove it. (Default: stores, then records, for
  // implementations that cannot name the key up front.)
  async Task<Result<string>> Save(Stream stream, Func<string, Task<Result<Unit>>> beforeUpload)
  {
    var saved = await this.Save(stream);
    if (!saved.IsSuccess())
      return saved;
    var intent = await beforeUpload(saved.SuccessOrDefault()!);
    return intent.IsSuccess() ? saved : intent.FailureOrDefault()!;
  }

  Task<Result<string>> Get(string key);

  // whether the stored object behind this key actually exists — used by the
  // ticket-health probe to surface dangling references without serving them
  Task<Result<bool>> Exists(string key);

  // permanently removes the stored object (PDPA wipe of ticket PDFs);
  // idempotent — a missing object is a success, not an error
  Task<Result<Unit>> Remove(string key);
}
