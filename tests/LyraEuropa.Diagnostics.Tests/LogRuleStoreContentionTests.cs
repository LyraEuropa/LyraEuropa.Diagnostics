// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.Logs;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>The rules file saved while something else has it open, on a real file in a temporary <c>zz-</c> folder.</summary>
public sealed class LogRuleStoreContentionTests : IDisposable
{
    private readonly TempLogFolder _folder = new("zz-rules-contention-");

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LogRuleStore Store(ILogger<LogRuleStore>? logger = null, Action<string, string>? move = null)
    {
        var directory = new LogDirectory(Options.Create(new LogsOptions { Directory = _folder.Path }), environment: null);
        return move is null ? new LogRuleStore(directory, logger) : new LogRuleStore(directory, logger) { Move = move };
    }

    private FileStream HoldOpen(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private string[] TemporaryFiles() => Directory.GetFiles(_folder.Path, "*.tmp");

    private static FileStream? TryHoldWithoutDeleteSharing(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (IOException)
        {
            return null; // in use, or gone: the caller tries again
        }
    }

    private string RulesPath => _folder.File(LogsOptions.DefaultRulesFile);

    [Fact]
    public async Task EveryChangeIsSaved_WhileFourThreadsReadTheRules()
    {
        var store = Store();
        Assert.Equal(LogRuleUpdate.Saved, await store.AddAsync("noise", null, Ct));
        var saved = 0;
        var badReads = 0;
        using var reading = new CountdownEvent(4);
        var done = false;
        var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            var first = true;
            while (!Volatile.Read(ref done))
            {
                var read = store.Load();
                if (read.Error is not null || read.Rules.Count != 1)
                    Interlocked.Increment(ref badReads);
                if (first)
                    reading.Signal();
                first = false;
            }
        })).ToList();
        readers.ForEach(reader => reader.Start());
        try
        {
            reading.Wait(Ct);
            for (var edit = 0; edit < 100; edit++)
            {
                if (await store.SetEnabledAsync(1, enabled: edit % 2 == 0, Ct) == LogRuleUpdate.Saved)
                    saved++;
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            readers.ForEach(reader => reader.Join());
        }

        Assert.Equal((100, 0), (saved, badReads));
    }

    // A handle of its own, outside the store's gate, is what another process reading the file is to the store.
    [Fact]
    public async Task AChange_WaitsForAnotherHolderOfTheFile_AndIsSaved()
    {
        var store = Store();
        Assert.Equal(LogRuleUpdate.Saved, await store.AddAsync("first", null, Ct));
        var holder = HoldOpen(RulesPath);
        var release = new Thread(() =>
        {
            Thread.Sleep(100);
            holder.Dispose();
        });
        release.Start();

        var update = await store.AddAsync("second", null, Ct);
        release.Join();

        Assert.Equal(LogRuleUpdate.Saved, update);
        Assert.Equal(["first", "second"], store.Load().Rules.Select(rule => rule.Pattern));
    }

    [Fact]
    public async Task AHolderThatStays_FailsTheChangeOnWindows_AndTheOldRulesAreKeptWhole()
    {
        var store = Store();
        Assert.Equal(LogRuleUpdate.Saved, await store.AddAsync("first", null, Ct));
        var before = File.ReadAllText(RulesPath);
        LogRuleUpdate update;
        using (HoldOpen(RulesPath))
            update = await store.AddAsync("second", null, Ct);

        // Windows refuses to rename over an open file; elsewhere the rename goes through at once.
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(LogRuleUpdate.WriteFailed, update);
            Assert.Equal(before, File.ReadAllText(RulesPath));
        }
        else
        {
            Assert.Equal(LogRuleUpdate.Saved, update);
        }
        Assert.Equal([LogsOptions.DefaultRulesFile], Directory.GetFiles(_folder.Path).Select(Path.GetFileName));
    }

    // A healthy file on a slow disk: every change ends, and the last one waits well over a second for those ahead.
    [Fact]
    public async Task ASlowButProgressingQueue_LosesNoChange()
    {
        using var capture = new WarningCapture();
        using var loggers = new LoggerFactory([capture]);
        var store = Store(loggers.CreateLogger<LogRuleStore>(), move: (from, to) =>
        {
            Thread.Sleep(300);
            File.Move(from, to, overwrite: true);
        });

        var updates = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(() => store.AddAsync("change " + i, null, Ct), Ct)));

        Assert.All(updates, update => Assert.Equal(LogRuleUpdate.Saved, update));
        Assert.Equal(6, store.Load().Rules.Count);
        Assert.Empty(capture.Events);
    }

    // The changes queued behind one the file refuses fail with it, without trying the file themselves; one made after
    // that tries again.
    [Fact]
    public async Task AChangeTheFileRefuses_FailsThoseQueuedBehindIt_ButNotTheNextOne()
    {
        using var capture = new WarningCapture();
        using var loggers = new LoggerFactory([capture]);
        using var trying = new ManualResetEventSlim();
        using var queuedAll = new ManualResetEventSlim();
        var refused = true;
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var store = Store(loggers.CreateLogger<LogRuleStore>(), move: (from, to) =>
        {
            targets.Add(from);
            trying.Set();
            queuedAll.Wait(TimeSpan.FromSeconds(10));
            if (Volatile.Read(ref refused))
                throw new IOException("zz-refused");
            File.Move(from, to, overwrite: true);
        });
        var first = Task.Run(() => store.AddAsync("first", null, Ct), Ct);
        Assert.True(trying.Wait(TimeSpan.FromSeconds(10), Ct));

        var queued = Enumerable.Range(1, 20).Select(i => store.AddAsync("queued " + i, null, Ct)).ToList();
        queuedAll.Set();
        Assert.Equal(LogRuleUpdate.WriteFailed, await first);
        var updates = await Task.WhenAll(queued);

        Assert.All(updates, update => Assert.Equal(LogRuleUpdate.WriteFailed, update));
        Assert.Single(targets);
        Assert.Equal(21, capture.Events.Count);
        Volatile.Write(ref refused, false);
        Assert.Equal(LogRuleUpdate.Saved, await store.AddAsync("later", null, Ct));
        Assert.Equal("later", Assert.Single(store.Load().Rules).Pattern);
    }

    // The first change is still inside when the second one's wait ends, so only the queue's bound can answer it.
    [Fact]
    public async Task AChangeAheadThatOutlastsTheQueueWait_LeavesTheNextOneNotSaved_AndWritesNothingOfIt()
    {
        using var capture = new WarningCapture();
        using var loggers = new LoggerFactory([capture]);
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var moves = 0;
        var directory = new LogDirectory(Options.Create(new LogsOptions { Directory = _folder.Path }), environment: null);
        var store = new LogRuleStore(directory, loggers.CreateLogger<LogRuleStore>())
        {
            QueueTimeout = TimeSpan.FromMilliseconds(100),
            Move = (from, to) =>
            {
                Interlocked.Increment(ref moves);
                inside.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                File.Move(from, to, overwrite: true);
            },
        };
        var first = Task.Run(() => store.AddAsync("first", null, Ct), Ct);
        LogRuleUpdate second;
        bool firstStillInside;
        try
        {
            Assert.True(inside.Wait(TimeSpan.FromSeconds(10), Ct));
            second = await store.AddAsync("second", null, Ct);
            firstStillInside = !first.IsCompleted;
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(LogRuleUpdate.WriteFailed, second);
        Assert.True(firstStillInside, "The second change was answered only after the first one ended.");
        Assert.Equal(LogRuleUpdate.Saved, await first);
        Assert.Equal(1, moves);
        Assert.Equal("first", Assert.Single(store.Load().Rules).Pattern);
        Assert.Empty(TemporaryFiles());
        Assert.StartsWith("Warning LyraEuropa.Diagnostics.Logs.LogRuleStore[1] ", Assert.Single(capture.Events), StringComparison.Ordinal);
    }

    // Without a bound on the queue, the hundredth change behind a held file waited a hundred seconds, its thread blocked.
    [Fact]
    public async Task ChangesQueuedBehindAHeldFile_HoldNoThread_AreAllAnsweredSoon_AndNoneIsLostSilently()
    {
        using var capture = new WarningCapture();
        using var loggers = new LoggerFactory([capture]);
        var store = Store(loggers.CreateLogger<LogRuleStore>());
        Assert.Equal(LogRuleUpdate.Saved, await store.AddAsync("first", null, Ct));
        LogRuleUpdate[] updates;
        TimeSpan queuing, answering;
        using (HoldOpen(RulesPath))
        {
            var held = Task.Run(() => store.AddAsync("change 0", null, Ct), Ct);
            // The first change is inside once its temporary file is there (where the rename is refused).
            SpinWait.SpinUntil(() => held.IsCompleted || TemporaryFiles().Length > 0, TimeSpan.FromSeconds(10));
            var started = Stopwatch.GetTimestamp();
            var queued = Enumerable.Range(1, 99).Select(i => store.AddAsync("change " + i, null, Ct)).ToList();
            queuing = Stopwatch.GetElapsedTime(started);
            updates = await Task.WhenAll(queued.Prepend(held));
            answering = Stopwatch.GetElapsedTime(started);
        }

        // The stored rules are exactly the changes that answered Saved, and every other one was logged.
        var saved = Enumerable.Range(0, updates.Length).Where(i => updates[i] == LogRuleUpdate.Saved).Select(i => "change " + i);
        Assert.Equal(saved.Prepend("first").Order(), store.Load().Rules.Select(rule => rule.Pattern).Order());
        Assert.All(updates, update => Assert.True(update is LogRuleUpdate.Saved or LogRuleUpdate.WriteFailed, update.ToString()));
        Assert.Equal(updates.Count(update => update == LogRuleUpdate.WriteFailed), capture.Events.Count);
        if (OperatingSystem.IsWindows())
        {
            Assert.All(updates, update => Assert.Equal(LogRuleUpdate.WriteFailed, update));
            Assert.True(queuing < TimeSpan.FromMilliseconds(900), $"Queuing blocked the caller for {queuing}.");
            // About one second: those queued fail with the change the file refused. The margin is for a busy machine.
            Assert.True(answering < TimeSpan.FromSeconds(5), $"The last answer came after {answering}.");
        }
        Assert.Empty(TemporaryFiles());
    }

    [Fact]
    public async Task ATemporaryFileThatCannotBeDeleted_DoesNotHideTheResult_AndIsLogged()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file that is open without delete sharing.");
        using var capture = new WarningCapture();
        using var loggers = new LoggerFactory([capture]);
        var store = Store(loggers.CreateLogger<LogRuleStore>());
        Assert.Equal(LogRuleUpdate.Saved, await store.AddAsync("first", null, Ct));

        using var rules = HoldOpen(RulesPath);
        var change = Task.Run(() => store.AddAsync("second", null, Ct), Ct);
        // The store's own rename holds the file at each attempt: take it between two of them. The change may also end,
        // and its file go, while this thread is stalled: the failure then says so.
        FileStream? taken = null;
        SpinWait.SpinUntil(() => change.IsCompleted
            || TemporaryFiles() is [var file, ..] && (taken = TryHoldWithoutDeleteSharing(file)) is not null, TimeSpan.FromSeconds(10));
        Assert.True(taken is not null, $"The temporary file was never held (change: {change.Status}).");
        using var temporary = taken;

        Assert.Equal(LogRuleUpdate.WriteFailed, await change);
        Assert.Single(TemporaryFiles());
        Assert.Collection(capture.Events,
            write => Assert.StartsWith("Warning LyraEuropa.Diagnostics.Logs.LogRuleStore[2] ", write, StringComparison.Ordinal),
            left =>
            {
                Assert.StartsWith("Warning LyraEuropa.Diagnostics.Logs.LogRuleStore[3] ", left, StringComparison.Ordinal);
                Assert.Contains(Path.GetFileName(temporary.Name), left, StringComparison.Ordinal);
            });
        Assert.Equal(2, capture.Causes.Count);
    }

    // A value a later version (or a hand edit) wrote: applying the other rules would let the next write rewrite that
    // one as something else, so the whole file is left as it is.
    [Theory]
    [InlineData("\"Regex\"")]
    [InlineData("7")]
    public async Task AnUnknownCategoryMatching_MakesTheFileUnreadable_AndItIsNeverRewritten(string match)
    {
        var json = $$"""{"nextId":3,"rules":[{"id":1,"pattern":"kept","enabled":true},{"id":2,"pattern":"new","category":"Shop","enabled":true,"categoryMatch":{{match}}}]}""";
        File.WriteAllText(RulesPath, json);
        var store = Store();

        var read = store.Load();

        Assert.NotNull(read.Error);
        Assert.Empty(read.Rules);
        Assert.Equal(LogRuleUpdate.Unreadable, await store.AddAsync("x", null, Ct));
        Assert.Equal(LogRuleUpdate.Unreadable, await store.DeleteAsync(1, Ct));
        Assert.Equal(json, File.ReadAllText(RulesPath));
    }

    [Fact]
    public void ARulesFileWithAByteOrderMark_IsRead()
    {
        File.WriteAllText(RulesPath, """{"rules":[{"id":1,"pattern":"marked","enabled":true}]}""", System.Text.Encoding.UTF8);

        var read = Store().Load();

        Assert.Null(read.Error);
        Assert.Equal("marked", Assert.Single(read.Rules).Pattern);
    }
}
