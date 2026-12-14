namespace App.Utility;

// Adapter-level conversion between persisted timestamps (timestamptz columns,
// surfaced by EF as DateTime) and the domain's DateTimeOffset instants. The
// schema and the public JSON stay unchanged: the database keeps its DateTime
// column and responses keep emitting a UTC DateTime ("...Z").
public static class UtcInstant
{
  // Persisted values are UTC instants. Npgsql hands back Kind=Utc; an
  // Unspecified value (any non-Npgsql read path) is read AS UTC, and a Local
  // one is converted — the machine's zone never leaks into the instant.
  public static DateTimeOffset ToInstant(this DateTime value) =>
    value.Kind == DateTimeKind.Local
      ? new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero)
      : new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);

  public static DateTimeOffset? ToInstant(this DateTime? value) =>
    value is null ? null : value.Value.ToInstant();

  // Converts at the offset-aware instant, so a non-UTC offset is normalised
  // rather than relabelled.
  public static DateTime ToUtc(this DateTimeOffset value) => value.UtcDateTime;

  public static DateTime? ToUtc(this DateTimeOffset? value) => value?.UtcDateTime;

  // A status history (status -> when it last changed) at the public edge:
  // same keys, each instant as the UTC DateTime the response always carried.
  public static Dictionary<string, DateTime> ToUtcStatuses(
    this IReadOnlyDictionary<string, DateTimeOffset> value
  ) => value.ToDictionary(x => x.Key, x => x.Value.UtcDateTime);
}
