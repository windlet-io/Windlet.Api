namespace Windlet.Contracts;

/// <summary>The lines a log read covers: a window and the narrowing a person or an agent asked for.</summary>
public sealed record LogFilter(
    DateTime From,
    DateTime To,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> ExcludedServices,
    string? Level,
    string? Text,
    string? CorrelationId);

public sealed record LogCount(string Name, long Count);

public sealed record LogBucket(DateTime At, long Lines, long Errors);

/// <summary>What a window holds. <see cref="Services"/> ignores the service narrowing, so a person can see what they left out.</summary>
public sealed record LogSummary(long Lines, long Errors, IReadOnlyList<LogCount> Services, IReadOnlyList<LogCount> Levels, string Bucket, IReadOnlyList<LogBucket> Timeline);

public sealed record LogLine(
    DateTime At,
    string Service,
    string Level,
    string? CorrelationId,
    string? CommandType,
    string Message,
    string? ErrorType,
    string? ErrorMessage,
    string? StackTrace,
    string? Logger,
    string? Pod,
    string? Node,
    string? Image);

public sealed record LogLinesPage(IReadOnlyList<LogLine> Lines, string? After);

/// <summary>The order a window's lines are read in. A column goes by the name a line carries it under on the wire.</summary>
public sealed record LogOrder(string Column, bool Ascending)
{
    public const string Time = "at";

    public static readonly LogOrder NewestFirst = new(Time, false);

    /// <summary>The message and the error's text are searched, never ordered: the store keeps no sortable copy of them.</summary>
    public static readonly IReadOnlyList<string> Columns = [Time, "service", "level", "correlationId", "errorType", "logger"];

    /// <summary>What a cursor carries of the order it was read in: continued under another, it would skip lines without a word.</summary>
    public string CursorTag => $"{Column}-{(Ascending ? "a" : "d")}";
}

/// <summary>
/// This platform's stream in the log store (telemetry, never a read model): what the services logged, kept 90 days. Success
/// false means the store did not answer, never that nothing was logged; a stream not made yet is an honest empty answer.
/// </summary>
public interface ILogStoreReader
{
    Task<(bool Success, LogSummary Summary)> TryGetSummaryAsync(LogFilter filter);
    Task<(bool Success, LogLinesPage Page)> TryListLinesAsync(LogFilter filter, LogOrder order, int limit, string? after);
}
