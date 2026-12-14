using App.StartUp.Database;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.Utility;
using CSharp_Result;
using Domain.Timings;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis.Extensions.Core.Abstractions;

namespace App.Modules.Timings.Data;

public class TimingRepository(
  MainDbContext db,
  IAcceleratorCache accelerator,
  ILogger<TimingRepository> logger
) : ITimingRepository
{
  public string RedisKey(TrainDirection direction) =>
    $"timing-train-direction-{direction.ToData()}";

  public async Task<Result<Timing?>> Get(TrainDirection direction)
  {
    try
    {
      logger.LogInformation("Getting timings for {@Direction}", direction);

      var redisKey = this.RedisKey(direction);
      // accelerator: bounded, fail-open, single flight; the database is the source
      TimingData? fromDb = null;
      var r = await accelerator.GetOrLoad<string[]>(
        redisKey,
        async () =>
        {
          logger.LogInformation("Getting timings for {@Direction} from database", direction);
          fromDb = await db
            .Timings.Where(x => x.Direction == direction.ToData())
            .FirstOrDefaultAsync();
          return fromDb?.Timings.Select(x => x.ToStandardTimeFormat()).ToArray();
        },
        TimeSpan.FromHours(1)
      );
      if (r == null)
        return (Timing?)null;
      if (fromDb is not null)
        return fromDb.ToDomain();

      logger.LogInformation("Obtained timings for {@Direction} from cache", direction);
      return new Timing
      {
        Principal = new()
        {
          Direction = direction,
          Record = new() { Timings = r.Select(x => x.ToTime()) },
        },
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed getting Timings for '{@Direction}'", direction);
      return e;
    }
  }

  public async Task<Result<TimingPrincipal>> Update(TrainDirection direction, TimingRecord record)
  {
    try
    {
      logger.LogInformation(
        "Updating Timing on '{@Direction}' with: {@Record} on Cache",
        direction,
        record.ToJson()
      );
      logger.LogInformation(
        "Updating Timing on '{@Direction}' with: {@Record} on Database",
        direction,
        record.ToJson()
      );

      var v1 = await db.Timings.Where(x => x.Direction == direction.ToData()).FirstOrDefaultAsync();

      if (v1 == null)
      {
        v1 = new TimingData { Direction = direction.ToData(), Timings = [] };
        var added = db.Timings.Add(v1);
        await db.SaveChangesAsync();
        await accelerator.Invalidate(this.RedisKey(direction));
        return added.Entity.ToPrincipal();
      }
      var v3 = v1.UpdateData(record);
      var updated = db.Timings.Update(v3);
      await db.SaveChangesAsync();
      // the database is written first; then the cached copy is deleted (epoch bump on failure)
      await accelerator.Invalidate(this.RedisKey(direction));
      return updated.Entity.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed updating Timing on '{@Direction}' with: {@Record}",
        direction,
        record.ToJson()
      );
      return e;
    }
  }
}
