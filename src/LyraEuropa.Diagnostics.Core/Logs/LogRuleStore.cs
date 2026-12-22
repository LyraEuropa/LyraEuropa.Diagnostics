// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LyraEuropa.Diagnostics.Logs;

/// <summary>
/// An exclusion rule: the entries whose rendered message contains <paramref name="Pattern"/> (ignoring case) and,
/// when <paramref name="Category"/> is set, whose category is exactly it, or contains it when
/// <see cref="CategoryMatch"/> says so (ignoring case either way), leave the journal for the excluded tab while the
/// rule is enabled. A rule only filters the view: nothing is deleted.
/// </summary>
/// <param name="Id">The rule's number, unique in the file.</param>
/// <param name="Pattern">The text the message contains.</param>
/// <param name="Category">The category it applies to, or null for every category.</param>
/// <param name="Enabled">Whether it excludes anything.</param>
public sealed record LogRule(int Id, string Pattern, string? Category, bool Enabled)
{
    /// <summary>The longest pattern or category a rule accepts.</summary>
    public const int MaxLength = 1000;

    /// <summary>How <see cref="Category"/> is compared: <see cref="LogCategoryMatch.Exact"/> unless the rule asks for
    /// <see cref="LogCategoryMatch.Contains"/>. Left out of the JSON when exact, so the rules written before keep
    /// their shape and their meaning.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public LogCategoryMatch CategoryMatch { get; init; }

    /// <summary>Whether the rule's text and category describe <paramref name="entry"/>, enabled or not.</summary>
    /// <param name="entry">The entry tested.</param>
    public bool Matches(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Message.Contains(Pattern, StringComparison.OrdinalIgnoreCase)
            && (Category is null || MatchesCategory(entry.Category, Category));
    }

    private bool MatchesCategory(string? category, string wanted) => CategoryMatch == LogCategoryMatch.Contains
        ? category?.Contains(wanted, StringComparison.OrdinalIgnoreCase) == true
        : string.Equals(category, wanted, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The rules as read: the list, or why they could not be read (then none applies).</summary>
/// <param name="Rules">The rules, in stored order.</param>
/// <param name="Error">Null when the rules were read (an absent file has none); the reason otherwise.</param>
public sealed record LogRuleSet(IReadOnlyList<LogRule> Rules, string? Error)
{
    /// <summary>The id the next rule of the file gets: ids are never reused, so a stale form never reaches a newer rule.</summary>
    internal int NextId { get; init; } = 1;
}

/// <summary>What a change to the rules came to.</summary>
public enum LogRuleUpdate
{
    /// <summary>Saved.</summary>
    Saved,

    /// <summary>No rule has the id the change named; nothing was written.</summary>
    NotFound,

    /// <summary>The stored rules exist but cannot be read: they are never overwritten, nothing was written.</summary>
    Unreadable,

    /// <summary>The file could not be written (read-only folder, full disk, locked file), by this change or by the one
    /// it was waiting for, or the changes ahead of this one did not finish in time: the old file is kept.</summary>
    WriteFailed,
}

/// <summary>
/// The default <see cref="ILogRuleStore"/>: the rules file of <see cref="LogsOptions.RulesFile"/>, as JSON. The
/// changes are made one at a time, each from its read to its write, so concurrent posts never lose a rule; the file is
/// written to a temporary file of the same folder and moved over the old one, so a reader never sees half a file. The
/// store never reads the file while it replaces it. A change waits its turn behind the changes ahead of it, holding no
/// thread, as long as they are saved and at most <see cref="QueueTimeout"/>; it then waits at most
/// <see cref="FileTimeout"/> for anything else holding the file open. When a change cannot be written, those already
/// waiting behind it fail with it. Each failure logs a warning and keeps the old file. The locks are those of one
/// store, so of one application instance (one service container): of two instances changing the same file at once, in
/// one process or in two, the last to write wins. An unreadable file is reported, never replaced.
/// The file is small and read and written synchronously.
/// </summary>
internal sealed class LogRuleStore(LogDirectory directory, ILogger<LogRuleStore>? logger = null) : ILogRuleEditor
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The longest wait for whatever else holds the file open.</summary>
    private static readonly TimeSpan FileTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait for the changes ahead while they are being saved: only a very slow disk reaches it.
    /// A test gives a shorter one.</summary>
    internal TimeSpan QueueTimeout { get; init; } = TimeSpan.FromSeconds(10);

    private static readonly Action<ILogger, string, Exception?> ChangeNotReached = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(1, "LogRulesChangeNotReached"),
        "A change to the rules file {RulesFile} was not saved: a change ahead of it could not be written, or those ahead did not finish in time.");

    private static readonly Action<ILogger, string, Exception?> WriteFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(2, "LogRulesWriteFailed"),
        "The rules file {RulesFile} could not be written; the old one is kept.");

    private static readonly Action<ILogger, string, Exception?> TemporaryLeft = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(3, "LogRulesTemporaryLeft"),
        "The temporary file {TemporaryFile} of the rules could not be deleted; it stays in the log folder.");

    /// <summary>Puts the temporary file in the place of the rules file; a test gives a slow or a failing one.</summary>
    internal Action<string, string> Move { get; init; } = static (from, to) => File.Move(from, to, overwrite: true);

    private readonly ILogger _logger = logger ?? NullLogger<LogRuleStore>.Instance;

    // One change at a time, from its read to its write. Awaited rather than blocked on: a queued change holds no thread.
    private readonly SemaphoreSlim _changes = new(1, 1);

    // The changes that could not be written. Raised inside _changes; read before waiting, to know if one failed meanwhile.
    private int _failures;

    // Held only while the file is open for reading or being replaced, so a read never waits for a change to retry.
    private readonly Lock _file = new();

    /// <summary>Reads the rules; an absent file has none.</summary>
    public LogRuleSet Load()
    {
        try
        {
            using var content = ReadContent();
            return content is null
                ? new LogRuleSet([], null)
                : FromDocument(JsonSerializer.Deserialize<RulesDocument>(content, Json));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new LogRuleSet([], exception.Message);
        }
    }

    /// <inheritdoc />
    public Task<LogRuleSet> LoadAsync(CancellationToken cancellationToken = default) => SyncTask.Run(Load, cancellationToken);

    // The whole file, or null when there is none: copied at once, so that it is open as briefly as can be.
    private MemoryStream? ReadContent()
    {
        lock (_file)
        {
            if (!File.Exists(directory.RulesPath))
                return null;
            using var stream = LogFileReader.OpenShared(directory.RulesPath);
            var content = new MemoryStream();
            stream.CopyTo(content);
            content.Position = 0;
            return content;
        }
    }

    private static LogRuleSet FromDocument(RulesDocument? document)
    {
        var rules = (document?.Rules ?? []).Where(rule => !string.IsNullOrWhiteSpace(rule?.Pattern)).ToList();
        // An unknown matching written as a name fails the reading; written as a number it gets this far. This version
        // cannot tell what such a rule excludes, and leaving it out would delete it at the next change.
        if (rules.Exists(rule => !Enum.IsDefined(rule.CategoryMatch)))
            return new LogRuleSet([], "A rule asks for an unknown category matching.");
        var next = Math.Max(document?.NextId ?? 1, AfterLast(rules));
        return new LogRuleSet(rules, null) { NextId = next };
    }

    /// <inheritdoc />
    public async Task<LogRuleUpdate> AddAsync(string pattern, string? category, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        CheckLength(pattern, category, nameof(pattern));
        var added = await InsertAsync(new LogRuleDefinition(pattern, category), cancellationToken).ConfigureAwait(false);
        return added.Update;
    }

    /// <inheritdoc />
    public Task<LogRuleUpdate> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default) =>
        RewriteAsync((rules, _) =>
        {
            var index = rules.FindIndex(rule => rule.Id == id);
            if (index < 0)
                return false;
            rules[index] = rules[index] with { Enabled = enabled };
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<LogRuleUpdate> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        RewriteAsync((rules, _) => rules.RemoveAll(rule => rule.Id == id) > 0, cancellationToken);

    /// <inheritdoc />
    public async Task<LogRuleChange> CreateAsync(LogRuleDefinition rule, CancellationToken cancellationToken = default)
    {
        Check(rule);
        return await InsertAsync(rule, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LogRuleChange> UpdateAsync(int id, LogRuleDefinition rule, CancellationToken cancellationToken = default)
    {
        Check(rule);
        var edited = Described(id, rule);
        var update = await RewriteAsync((rules, _) =>
        {
            var index = rules.FindIndex(stored => stored.Id == id);
            if (index < 0)
                return false;
            rules[index] = edited;
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return Change(update, edited);
    }

    private async Task<LogRuleChange> InsertAsync(LogRuleDefinition definition, CancellationToken cancellationToken)
    {
        LogRule? added = null;
        var update = await RewriteAsync((rules, next) =>
        {
            added = Described(next, definition);
            rules.Add(added);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return Change(update, added);
    }

    private static LogRuleChange Change(LogRuleUpdate update, LogRule? rule) =>
        new(update, update == LogRuleUpdate.Saved ? rule : null);

    // Without a category there is nothing to compare, so no matching is kept.
    private static LogRule Described(int id, LogRuleDefinition definition) =>
        new(id, definition.Pattern, definition.Category, definition.Enabled)
        {
            CategoryMatch = definition.Category is null ? LogCategoryMatch.Exact : definition.CategoryMatch,
        };

    private static void Check(LogRuleDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Pattern, nameof(definition));
        CheckLength(definition.Pattern, definition.Category, nameof(definition));
        if (!Enum.IsDefined(definition.CategoryMatch))
            throw new ArgumentOutOfRangeException(nameof(definition), definition.CategoryMatch, "Unknown category matching.");
    }

    private static void CheckLength(string pattern, string? category, string parameter)
    {
        if (pattern.Length > LogRule.MaxLength || category?.Length > LogRule.MaxLength)
            throw new ArgumentException($"The pattern and the category are at most {LogRule.MaxLength} characters.", parameter);
    }

    private async Task<LogRuleUpdate> RewriteAsync(Func<List<LogRule>, int, bool> change, CancellationToken cancellationToken)
    {
        var failures = Volatile.Read(ref _failures);
        if (!await _changes.WaitAsync(QueueTimeout, cancellationToken).ConfigureAwait(false))
            return NotReached();
        try
        {
            // A file that stays locked makes each change slow to fail: those that waited behind one it refused do not try
            // it in turn, or they would pile up.
            if (_failures != failures)
                return NotReached();
            var update = Rewrite(change);
            if (update == LogRuleUpdate.WriteFailed)
                Interlocked.Increment(ref _failures);
            return update;
        }
        finally
        {
            _changes.Release();
        }
    }

    private LogRuleUpdate NotReached()
    {
        ChangeNotReached(_logger, directory.RulesFile, null);
        return LogRuleUpdate.WriteFailed;
    }

    private LogRuleUpdate Rewrite(Func<List<LogRule>, int, bool> change)
    {
        var set = Load();
        if (set.Error is not null)
            return LogRuleUpdate.Unreadable;
        var rules = set.Rules.ToList();
        if (!change(rules, set.NextId))
            return LogRuleUpdate.NotFound;
        return Save(rules, Math.Max(set.NextId, AfterLast(rules))) ? LogRuleUpdate.Saved : LogRuleUpdate.WriteFailed;
    }

    private bool Save(List<LogRule> rules, int nextId)
    {
        var temporary = Path.Combine(directory.FullPath, $"{directory.RulesFile}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory.FullPath);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new RulesDocument(nextId, rules), Json));
            Replace(temporary);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteFailed(_logger, directory.RulesFile, exception);
            return false;
        }
        finally
        {
            DeleteLeftover(temporary);
        }
    }

    // Left behind only when the move failed: the rules file prefix keeps it out of the purge, so it goes now. A failure
    // to delete it must not replace what the change came to.
    private void DeleteLeftover(string temporary)
    {
        try
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TemporaryLeft(_logger, Path.GetFileName(temporary), exception);
        }
    }

    // Windows refuses to rename over a file that is open, even one shared for deletion. This store's own reads are kept
    // out by _file; anything else (another process, an editor, an antivirus) is waited for, at most FileTimeout.
    private void Replace(string temporary)
    {
        var started = Stopwatch.GetTimestamp();
        var pause = 1;
        while (true)
        {
            try
            {
                lock (_file)
                    Move(temporary, directory.RulesPath);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                && Stopwatch.GetElapsedTime(started) < FileTimeout)
            {
                Thread.Sleep(pause);
                pause = Math.Min(pause * 2, 32);
            }
        }
    }

    private static int AfterLast(List<LogRule> rules) => rules.Select(rule => rule.Id).DefaultIfEmpty(0).Max() + 1;

    private sealed record RulesDocument(int? NextId, List<LogRule>? Rules);
}
