// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LyraEuropa.Diagnostics.RemoteAssistance;

namespace LyraEuropa.Diagnostics.Tests;

/// <summary>
/// The sessions of remote assistance on the real service, its clock moved by hand: the code (six digits, single use,
/// expiry), the limits on wrong codes and on generated codes, the tenant, the stop by either side, the expiry of a
/// running session, the user who left, and the journal of every step.
/// </summary>
public sealed class RemoteAssistanceServiceTests : IDisposable
{
    private static readonly RemotePageView Page = new("<!DOCTYPE html><html></html>", "https://app.example/x", "X", 800, 600, 0, 0);

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly RecordingJournal _journal = new();
    private readonly RemoteAssistanceOptions _options = new();
    private readonly Lazy<RemoteAssistanceService> _service;

    public RemoteAssistanceServiceTests() =>
        _service = new Lazy<RemoteAssistanceService>(() => new RemoteAssistanceService(Options.Create(_options), _journal, _clock));

    private RemoteAssistanceService Service => _service.Value;

    public void Dispose()
    {
        if (_service.IsValueCreated)
            _service.Value.Dispose();
    }

    [Fact]
    public void ACode_IsSixDigits_AndEachSessionHasItsOwnUnguessableIdentifier()
    {
        _options.MaxCodesPerUser = 100;
        var issued = Enumerable.Range(0, 50).Select(index => Service.Issue(Principals.Participant($"user-{index}"))).ToList();

        Assert.All(issued, item => Assert.Equal(IssueOutcome.Issued, item.Outcome));
        Assert.All(issued, item => Assert.Matches("^[0-9]{6}$", item.Code!));
        Assert.Equal(50, issued.Select(item => item.Code).Distinct().Count()); // waiting codes never collide
        Assert.All(issued, item => Assert.Equal(22, item.Session!.Id.Length)); // 128 random bits, base64url
        Assert.Equal(50, issued.Select(item => item.Session!.Id).Distinct().Count());
        Assert.Equal(50, _journal.Of(RemoteAssistanceEvent.CodeIssued).Length);
    }

    [Fact]
    public void TheRightCode_StartsTheSession_OnlyOnce()
    {
        var user = Principals.Participant("alice");
        var (_, session, code) = Service.Issue(user);

        var first = Service.Redeem(Principals.Participant("bob"), code);
        var second = Service.Redeem(Principals.Participant("carol"), code);

        Assert.Equal(RedeemOutcome.Started, first.Outcome);
        Assert.Same(session, first.Session);
        Assert.Equal(RemoteAssistanceState.Active, session!.State);
        Assert.Equal("bob", session.Viewer!.Id);
        Assert.Equal(_clock.GetUtcNow() + _options.SessionLifetime, session.EndsAt);
        Assert.Empty(session.Code); // the digits are wiped once used
        Assert.Equal(RedeemOutcome.Rejected, second.Outcome);
        var started = Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionStarted));
        Assert.Equal((session.Id, "alice", "bob", _clock.GetUtcNow()), (started.SessionId, started.UserId, started.ViewerId, started.At));
    }

    [Fact]
    public void ACode_ExpiresAfterItsLifetime()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));

        _clock.Advance(_options.CodeLifetime);
        var attempt = Service.Redeem(Principals.Participant("bob"), code);

        Assert.Equal(RedeemOutcome.Rejected, attempt.Outcome);
        Assert.Equal(RemoteAssistanceState.Ended, session!.State);
        var withdrawn = Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeWithdrawn));
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonExpired, withdrawn.Reason);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonUnknownCode, Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeRejected)).Reason);
    }

    [Fact]
    public void ACodeStillValid_OneTickBeforeItsExpiry_IsAccepted()
    {
        var (_, _, code) = Service.Issue(Principals.Participant("alice"));

        _clock.Advance(_options.CodeLifetime - TimeSpan.FromTicks(1));

        Assert.Equal(RedeemOutcome.Started, Service.Redeem(Principals.Participant("bob"), code).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("١٢٣٤٥٦")] // Arabic-Indic digits are not ASCII digits
    public void AMalformedCode_IsAWrongCode(string? code)
    {
        Service.Issue(Principals.Participant("alice"));

        Assert.Equal(RedeemOutcome.Rejected, Service.Redeem(Principals.Participant("bob"), code).Outcome);
        Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeRejected));
    }

    [Fact]
    public void TooManyWrongCodes_LockTheAssistantOut_EvenForTheRightCode_UntilTheWindowMovesOn()
    {
        var (_, _, code) = Service.Issue(Principals.Participant("alice"));
        var bob = Principals.Participant("bob");

        for (var attempt = 0; attempt < _options.MaxFailedAttemptsPerViewer; attempt++)
            Assert.Equal(RedeemOutcome.Rejected, Service.Redeem(bob, Wrong(code!)).Outcome);
        var locked = Service.Redeem(bob, code);

        Assert.Equal(RedeemOutcome.Refused, locked.Outcome);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonViewerLockedOut, Assert.Single(_journal.Of(RemoteAssistanceEvent.AttemptRefused)).Reason);
        // Another assistant is not locked out by bob's mistakes.
        Assert.Equal(RedeemOutcome.Rejected, Service.Redeem(Principals.Participant("carol"), Wrong(code!)).Outcome);

        _clock.Advance(_options.AttemptWindow);
        var (_, _, fresh) = Service.Issue(Principals.Participant("dave"));
        Assert.Equal(RedeemOutcome.Started, Service.Redeem(bob, fresh).Outcome);
    }

    [Fact]
    public void TooManyWrongCodes_FromAllAssistantsTogether_RefuseEveryAttempt()
    {
        _options.MaxFailedAttemptsTotal = 3;
        var (_, _, code) = Service.Issue(Principals.Participant("alice"));

        for (var viewer = 0; viewer < 3; viewer++)
            Service.Redeem(Principals.Participant($"viewer-{viewer}"), Wrong(code!));

        Assert.Equal(RedeemOutcome.Refused, Service.Redeem(Principals.Participant("fresh"), code).Outcome);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonTooManyAttempts, Assert.Single(_journal.Of(RemoteAssistanceEvent.AttemptRefused)).Reason);
    }

    [Fact]
    public void ACodeOfAnotherTenant_IsRejected_AndStaysUsableInItsOwnTenant()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice", tenant: "acme"));

        var foreign = Service.Redeem(Principals.Participant("bob", tenant: "globex"), code);
        var local = Service.Redeem(Principals.Participant("carol", tenant: "acme"), code);

        Assert.Equal(RedeemOutcome.Rejected, foreign.Outcome);
        var rejected = Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeRejected));
        Assert.Equal((session!.Id, "alice", "bob", RemoteAssistanceJournalEntry.ReasonOtherTenant),
            (rejected.SessionId, rejected.UserId, rejected.ViewerId, rejected.Reason));
        Assert.Equal(RedeemOutcome.Started, local.Outcome);
    }

    [Fact]
    public void AUser_GeneratesALimitedNumberOfCodesPerWindow()
    {
        _options.MaxCodesPerUser = 2;
        var alice = Principals.Participant("alice");

        Assert.Equal(IssueOutcome.Issued, Service.Issue(alice).Outcome);
        Assert.Equal(IssueOutcome.Issued, Service.Issue(alice).Outcome);
        Assert.Equal(IssueOutcome.TooManyCodes, Service.Issue(alice).Outcome);
        Assert.Equal(IssueOutcome.Issued, Service.Issue(Principals.Participant("bob")).Outcome);
        _clock.Advance(_options.AttemptWindow);
        Assert.Equal(IssueOutcome.Issued, Service.Issue(alice).Outcome);
    }

    [Fact]
    public void TheWaitingCodes_AreCapped_AllUsersTogether()
    {
        _options.MaxPendingCodes = 2;

        Service.Issue(Principals.Participant("a"));
        Service.Issue(Principals.Participant("b"));

        Assert.Equal(IssueOutcome.TooManyPending, Service.Issue(Principals.Participant("c")).Outcome);
    }

    [Fact]
    public void ANewCode_ReplacesTheUsersPreviousCodeAndSession()
    {
        var alice = Principals.Participant("alice");
        var (_, running, firstCode) = Service.Issue(alice);
        Service.Redeem(Principals.Participant("bob"), firstCode);
        var (_, waiting, secondCode) = Service.Issue(alice);

        var (_, latest, _) = Service.Issue(alice);

        Assert.Equal(RemoteAssistanceState.Ended, running!.State);
        Assert.Equal(RemoteAssistanceState.Ended, waiting!.State);
        Assert.Equal(RemoteAssistanceState.Pending, latest!.State);
        Assert.Equal(RedeemOutcome.Rejected, Service.Redeem(Principals.Participant("bob"), secondCode).Outcome);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonReplaced, Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionEnded)).Reason);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonReplaced, Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeWithdrawn)).Reason);
    }

    [Fact]
    public void TheUser_StopsTheSession_AndTheJournalSaysWhoWhomWhenAndHow()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));
        Service.Redeem(Principals.Participant("bob"), code);
        for (var seconds = 0; seconds < 180; seconds += 15)
        {
            _clock.Advance(TimeSpan.FromSeconds(15));
            Assert.NotNull(Service.FindForUser(session!.Id, Principals.Participant("alice"))); // their browser answers
        }

        Assert.False(Service.Stop(session!.Id, Principals.Participant("mallory")));
        Assert.True(Service.Stop(session.Id, Principals.Participant("alice")));

        Assert.Equal(RemoteAssistanceState.Ended, session.State);
        Assert.Null(session.Page);
        var ended = Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionEnded));
        Assert.Equal((session.Id, "alice", "bob", _clock.GetUtcNow(), RemoteAssistanceJournalEntry.ReasonStoppedByUser),
            (ended.SessionId, ended.UserId, ended.ViewerId, ended.At, ended.Reason));
        Assert.False(Service.Stop(session.Id, Principals.Participant("alice"))); // already over
        Assert.Equal(PublishOutcome.NotFound, Service.Publish(session.Id, Principals.Participant("alice"), Page));
    }

    [Fact]
    public void TheAssistant_StopsTheSession()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));
        Service.Redeem(Principals.Participant("bob"), code);

        Assert.True(Service.Stop(session!.Id, Principals.Participant("bob")));

        Assert.Equal(RemoteAssistanceJournalEntry.ReasonStoppedByViewer, Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionEnded)).Reason);
    }

    [Fact]
    public void TheUser_CancelsAWaitingCode()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));

        Assert.True(Service.Stop(session!.Id, Principals.Participant("alice")));

        Assert.Equal(RemoteAssistanceJournalEntry.ReasonStoppedByUser, Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeWithdrawn)).Reason);
        Assert.Equal(RedeemOutcome.Rejected, Service.Redeem(Principals.Participant("bob"), code).Outcome);
    }

    [Fact]
    public void ThePage_IsKeptOnlyWhileTheSessionRuns_AndOnlyFromItsUser()
    {
        var alice = Principals.Participant("alice");
        var (_, session, code) = Service.Issue(alice);

        Assert.Equal(PublishOutcome.NotActive, Service.Publish(session!.Id, alice, Page)); // before the consent is used
        Service.Redeem(Principals.Participant("bob"), code);
        Assert.Equal(PublishOutcome.NotFound, Service.Publish(session.Id, Principals.Participant("mallory"), Page));
        Assert.Equal(PublishOutcome.NotFound, Service.Publish("unknown", alice, Page));
        var version = session.Version;
        Assert.Equal(PublishOutcome.Shown, Service.Publish(session.Id, alice, Page));

        Assert.Same(Page, session.Page);
        Assert.True(session.Version > version);
    }

    [Fact]
    public void ARunningSession_EndsAtItsLifetime_AndTheSweepJournalsIt()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));
        Service.Redeem(Principals.Participant("bob"), code);

        _clock.Advance(_options.SessionLifetime);
        Service.Sweep();

        Assert.Equal(RemoteAssistanceState.Ended, session!.State);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonExpired, Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionEnded)).Reason);
        Assert.Null(Service.FindForViewer(session.Id, Principals.Participant("bob")));
    }

    /// <summary>A closed tab, a sign-out: the assistant must not keep the last page until the session expires.</summary>
    [Fact]
    public void ASessionItsUserLeft_Ends_AndItsLastPageIsGone()
    {
        var alice = Principals.Participant("alice");
        var (_, session, code) = Service.Issue(alice);
        Service.Redeem(Principals.Participant("bob"), code);
        Service.Publish(session!.Id, alice, Page);

        _clock.Advance(_options.UserAbsenceTimeout - TimeSpan.FromTicks(1));
        Service.Sweep();
        Assert.Equal(RemoteAssistanceState.Active, session.State);
        _clock.Advance(TimeSpan.FromTicks(1));
        Service.Sweep();

        Assert.Equal(RemoteAssistanceState.Ended, session.State);
        Assert.Null(session.Page);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonUserLeft, session.Status().Reason);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonUserLeft, Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionEnded)).Reason);
        Assert.Null(Service.FindForUser(session.Id, alice)); // too late: it does not come back
    }

    [Fact]
    public void AnyRequestOfTheUser_KeepsTheSession_NobodyElsesDoes()
    {
        var alice = Principals.Participant("alice");
        var bob = Principals.Participant("bob");
        var (_, session, code) = Service.Issue(alice);
        Service.Redeem(bob, code);
        var id = session!.Id;
        var almost = _options.UserAbsenceTimeout - TimeSpan.FromSeconds(1);

        foreach (var request in new Func<object?>[]
        {
            () => Service.FindForUser(id, alice), // the stream opens again, a ping is answered
            () => Service.AdmitSnapshot(id, alice),
            () => Service.WithholdPage(id, alice),
        })
        {
            _clock.Advance(almost);
            request();
            Assert.Equal(RemoteAssistanceState.Active, session.State);
        }

        _clock.Advance(almost);
        Service.FindForViewer(id, bob);
        Service.FindForUser(id, Principals.Participant("mallory"));
        Service.AdmitSnapshot(id, bob);
        Service.WithholdPage(id, bob);
        Assert.Equal(RemoteAssistanceState.Active, session.State);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Service.Sweep();
        Assert.Equal(RemoteAssistanceState.Ended, session.State);
    }

    /// <summary>Whichever request comes first after the absence finds the session over, before the timer has looked.</summary>
    [Theory]
    [InlineData("present")]
    [InlineData("snapshot")]
    [InlineData("withheld")]
    public void ARequestThatComesTooLate_DoesNotBringTheSessionBack(string request)
    {
        var alice = Principals.Participant("alice");
        var (_, session, code) = Service.Issue(alice);
        Service.Redeem(Principals.Participant("bob"), code);
        _clock.Advance(_options.UserAbsenceTimeout);
        Assert.Equal(RemoteAssistanceState.Active, session!.State);

        var served = request switch
        {
            "present" => Service.FindForUser(session.Id, alice) is not null,
            "snapshot" => Service.AdmitSnapshot(session.Id, alice) == SnapshotAdmission.Admitted,
            _ => Service.WithholdPage(session.Id, alice),
        };

        Assert.False(served);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonUserLeft, session.EndReason);
    }

    [Fact]
    public void AWaitingCode_DoesNotNeedItsUserThere_AndTheirAbsenceCountsFromTheStart()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));
        _clock.Advance(TimeSpan.FromMinutes(4));

        Assert.Equal(RedeemOutcome.Started, Service.Redeem(Principals.Participant("bob"), code).Outcome);
        _clock.Advance(_options.UserAbsenceTimeout - TimeSpan.FromSeconds(1));
        Service.Sweep();

        Assert.Equal(RemoteAssistanceState.Active, session!.State);
    }

    [Fact]
    public void SignsOfLife_DoNotOutlastTheSessionsLifetime()
    {
        var alice = Principals.Participant("alice");
        var (_, session, code) = Service.Issue(alice);
        Service.Redeem(Principals.Participant("bob"), code);

        for (var elapsed = TimeSpan.Zero; elapsed < _options.SessionLifetime; elapsed += TimeSpan.FromSeconds(30))
        {
            Assert.NotNull(Service.FindForUser(session!.Id, alice));
            _clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Null(Service.FindForUser(session!.Id, alice));
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonExpired, session.EndReason);
    }

    [Fact]
    public void FindingASession_RequiresBeingItsUserOrItsAssistant()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));

        Assert.Same(session, Service.FindForUser(session!.Id, Principals.Participant("alice")));
        Assert.Null(Service.FindForUser(session.Id, Principals.Participant("bob")));
        Assert.Null(Service.FindForUser(session.Id, Principals.Participant("alice", tenant: "other")));
        Assert.Null(Service.FindForViewer(session.Id, Principals.Participant("bob"))); // not entered yet
        Service.Redeem(Principals.Participant("bob"), code);
        Assert.Same(session, Service.FindForViewer(session.Id, Principals.Participant("bob")));
        Assert.Null(Service.FindForViewer(session.Id, Principals.Participant("alice")));
    }

    [Fact]
    public void Stopping_TheApplication_EndsEverySession_Journaled()
    {
        var (_, running, code) = Service.Issue(Principals.Participant("alice"));
        Service.Redeem(Principals.Participant("bob"), code);
        Service.Issue(Principals.Participant("carol"));

        Service.Dispose();

        Assert.Equal(RemoteAssistanceState.Ended, running!.State);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonShutdown, Assert.Single(_journal.Of(RemoteAssistanceEvent.SessionEnded)).Reason);
        Assert.Equal(RemoteAssistanceJournalEntry.ReasonShutdown, Assert.Single(_journal.Of(RemoteAssistanceEvent.CodeWithdrawn)).Reason);
    }

    [Fact]
    public async Task AWait_CompletesAtTheNextChange()
    {
        var (_, session, code) = Service.Issue(Principals.Participant("alice"));
        var seen = session!.Version;
        var wait = session.WaitForChangeAsync(seen, TimeSpan.FromMinutes(5), TimeProvider.System, TestContext.Current.CancellationToken);

        Assert.False(wait.IsCompleted);
        Service.Redeem(Principals.Participant("bob"), code);
        await wait.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(session.WaitForChangeAsync(seen, TimeSpan.FromMinutes(5), TimeProvider.System, TestContext.Current.CancellationToken).IsCompleted);
        Assert.Equal(new RemoteAssistanceStatus("active", "Name alice", "Name bob", session.EndsAt, null), session.Status());
    }

    [Fact]
    public void AParticipant_NeedsAnAuthenticatedIdentifier_AndATenantWhenTheApplicationHasTenants()
    {
        var options = new RemoteAssistanceOptions();
        var tenants = new RemoteAssistanceOptions { TenantClaimType = "tenant" };

        Assert.Null(RemoteAssistanceParticipant.From(null, options));
        Assert.Null(RemoteAssistanceParticipant.From(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "x")])), options));
        Assert.Null(RemoteAssistanceParticipant.From(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "x")], "Test")), options));
        Assert.Null(RemoteAssistanceParticipant.From(Principals.Of("alice"), tenants));
        Assert.Equal(new RemoteAssistanceParticipant("alice", "Name alice", null), RemoteAssistanceParticipant.From(Principals.Of("alice", "acme"), options));
        Assert.Equal(new RemoteAssistanceParticipant("alice", "Name alice", "acme"), RemoteAssistanceParticipant.From(Principals.Of("alice", "acme"), tenants));
        var unnamed = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "id-7")], "Test"));
        Assert.Equal("id-7", RemoteAssistanceParticipant.From(unnamed, options)!.DisplayName);
    }

    [Fact]
    public void TheDefaultJournal_LogsARefusalAsAWarning_AndASessionStartBelowWarning()
    {
        var capture = new WarningCapture();
        using var loggers = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var journal = new LoggerRemoteAssistanceJournal(loggers);

        journal.Record(new RemoteAssistanceJournalEntry(RemoteAssistanceEvent.SessionStarted, _clock.GetUtcNow(), "s1", "alice", "bob", null));
        journal.Record(new RemoteAssistanceJournalEntry(RemoteAssistanceEvent.AttemptRefused, _clock.GetUtcNow(), null, null, "bob", RemoteAssistanceJournalEntry.ReasonViewerLockedOut));

        var warning = Assert.Single(capture.Events);
        Assert.Contains("AttemptRefused", warning, StringComparison.Ordinal);
        Assert.Contains("viewer-locked-out", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void TheValidator_AcceptsTheDefaults_AndRefusesWeakSettings()
    {
        var validator = new RemoteAssistanceOptionsValidator();
        var weak = new RemoteAssistanceOptions
        {
            CodeLifetime = TimeSpan.FromHours(1),
            SessionLifetime = TimeSpan.Zero,
            UserAbsenceTimeout = TimeSpan.FromSeconds(10),
            AttemptWindow = TimeSpan.FromSeconds(1),
            MaxFailedAttemptsPerViewer = 1000,
            MaxFailedAttemptsTotal = 0,
            MaxCodesPerUser = 0,
            MaxPendingCodes = 1_000_000,
            MaxSnapshotBytes = 10,
            MaxSnapshotNodes = 1,
            MaxSnapshotsPerMinute = 0,
            UserIdClaimType = " ",
            TenantClaimType = " ",
        };
        weak.ViewerRoles.Add(" "); // a blank role; an empty list means the default roles

        Assert.True(validator.Validate(null, new RemoteAssistanceOptions()).Succeeded);
        var failures = validator.Validate(null, weak).Failures!.ToList();

        Assert.Equal(14, failures.Count);
        Assert.Contains(failures, failure => failure.Contains("CodeLifetime", StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("UserAbsenceTimeout", StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("ViewerRoles", StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("MaxSnapshotsPerMinute", StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("TenantClaimType", StringComparison.Ordinal));
    }

    /// <summary>A well-formed code that is not <paramref name="code"/>.</summary>
    private static string Wrong(string code) => code == "000000" ? "000001" : "000000";
}
