using System.Security.Claims;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.Jobs;
using ExchangeAdminWeb.Services.Progress;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using NSubstitute;
using Page = ExchangeAdminWeb.Components.Pages.Comms10k;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// Every row and mail a Comms-10k click writes itself - a replace's refusals, a job's cancel or removal - names the account
/// the click's first ask read (Unknown when it read none) and carries that account's address, never the account the page
/// was opened with or its address. A queued job's own rows are the job's owner's, and are not these.
/// </summary>
public sealed partial class Comms10kRefusalTests
{
    private const string C9OperatorAddress = "10.0.0.51";
    private const string C9OtherAddress = "10.0.0.52";
    private const string C9Other = "OTHER\\fresh-operator";

    public static TheoryData<bool, bool> C9Controls => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    // The page opened under another account; the circuit's address is its own, or it has none and each account has the
    // address last seen for it. Answers the address a row of the operator's click carries.
    private static string C9OpenedByAnotherAccount(Page page, bool noCircuitAddress)
    {
        var info = new ClientInfoService { IpAddress = noCircuitAddress ? "Unknown" : ClickActorCases.CircuitAddress };
        info.StoreForUser(ClickActorCases.Opener, ClickActorCases.OpenerAddress, "agent");
        info.StoreForUser(C5Owner, C9OperatorAddress, "agent");
        info.StoreForUser(C9Other, C9OtherAddress, "agent");
        SetPageProperty(page, "ClientInfo", info);
        SetField(page, "currentUser", ClickActorCases.Opener);
        SetField(page, "clientIpAddress", noCircuitAddress ? ClickActorCases.OpenerAddress : ClickActorCases.CircuitAddress);
        return noCircuitAddress ? C9OperatorAddress : ClickActorCases.CircuitAddress;
    }

    private static ClaimsPrincipal C9Operator(string name = C5Owner, string sid = C5AccountSid) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.PrimarySid, sid), new Claim(ClaimTypes.GroupSid, C5GroupSid)], "test"));

    private static ClaimsPrincipal C9NoAccount() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, "EXAMPLE\\no-account-sid"), new Claim(ClaimTypes.GroupSid, C5GroupSid)], "test"));

    private sealed class C9NameThrowingIdentity() : ClaimsIdentity(
        [new Claim(ClaimTypes.PrimarySid, C5AccountSid), new Claim(ClaimTypes.GroupSid, C5GroupSid)], "test")
    {
        public override string? Name => throw new InvalidOperationException("the account's name could not be looked up");
    }

    // The circuit holds the first principal at its first read and the second at every read after it.
    private static AuthenticationStateProvider C9ChangingAccount(ClaimsPrincipal first, ClaimsPrincipal then)
    {
        var reads = 0;
        var provider = Substitute.For<AuthenticationStateProvider>();
        provider.GetAuthenticationStateAsync().Returns(_ =>
            Task.FromResult(new AuthenticationState(Interlocked.Increment(ref reads) == 1 ? first : then)));
        return provider;
    }

    private static IAuthorizationService C9Policies(bool allowed)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(allowed ? AuthorizationResult.Success() : AuthorizationResult.Failed()));
        return authorization;
    }

    // A job control's one row names the account and carries the address given.
    private static void C9AssertTheControlRow(Fixture fixture, string? account, string address)
    {
        var row = Assert.Single(fixture.C5ControlAudits());
        Assert.Equal(account is null ? "Unknown" : ClickActorCases.RowUser(account), row.GetProperty("user").GetString());
        Assert.Equal(address, row.GetProperty("ip").GetString());
        Assert.Equal(account ?? "Unknown", row.GetProperty("Actor").GetString());
    }

    // The replace page, the file approved: a click on Replace submits it.
    private static (Page Page, BulkJobRepository Repository) C9ReplacePage(Fixture fixture, IActivityProgress progress)
    {
        var (page, repository) = C5Page(fixture, progress);
        SetField(page, "resolveResult", CompleteResolution());
        SetField(page, "confirmation", new Comms10kConfirmation([Address], "members.csv", "INC123", CompleteResolution().ResolvedMembers));
        return (page, repository);
    }

    // ---- a job's cancel or removal ----

    // The page opened under another account and the control clicked under the job's owner, who is allowed: the row names
    // the owner and carries its address.
    [Theory]
    [MemberData(nameof(C9Controls))]
    public async Task C9AnAllowedJobControl_UnderAnotherAccount_IsRecordedUnderTheAccountThatClicked(bool delete, bool noCircuitAddress)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C5Page(fixture, progress);
        var id = delete ? "own-finished" : "own-active";
        repository.Insert(C5Job(id, delete ? BulkJobStatus.Completed : BulkJobStatus.Queued));
        var address = C9OpenedByAnotherAccount(page, noCircuitAddress);
        SetPageProperty(page, "AuthStateProvider", C5Authentication(C9Operator()));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: true));

        await C5Invoke(page, "ChangeOwnedJob", id, delete);

        Assert.Equal("Success", Assert.Single(fixture.C5ControlAudits()).GetProperty("result").GetString());
        C9AssertTheControlRow(fixture, C5Owner, address);
    }

    // With no circuit address, a control refused at its first ask carries the address of the account that ask read; one that
    // read no account says Unknown - never the page-opener's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C9AJobControlRefusedAtItsFirstAsk_WithNoCircuitAddress_CarriesTheAddressOfTheAccountTheAskRead(bool readNoAccount)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C5Page(fixture, progress);
        repository.Insert(C5Job("own-active"));
        C9OpenedByAnotherAccount(page, noCircuitAddress: true);
        SetPageProperty(page, "AuthStateProvider", C5Authentication(readNoAccount ? C9NoAccount() : C9Operator()));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: false));

        await C5Invoke(page, "ChangeOwnedJob", "own-active", false);

        Assert.Equal(BulkJobStatus.Queued, repository.Get("own-active")!.Status);
        C9AssertTheControlRow(fixture, readNoAccount ? null : C5Owner, readNoAccount ? "Unknown" : C9OperatorAddress);
    }

    // The store's ask refuses because the circuit came to hold another account after the click's first ask: the row names
    // the account that clicked, with its address, and the job is untouched.
    [Fact]
    public async Task C9AJobControlRefusedAtTheWrite_AfterTheAccountChanged_IsRecordedUnderTheAccountThatClicked()
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C5Page(fixture, progress);
        repository.Insert(C5Job("own-active"));
        C9OpenedByAnotherAccount(page, noCircuitAddress: true);
        SetPageProperty(page, "AuthStateProvider", C9ChangingAccount(C9Operator(), C9Operator(C9Other, C5OtherAccountSid)));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: true));

        await C5Invoke(page, "ChangeOwnedJob", "own-active", false);

        Assert.Equal(BulkJobStatus.Queued, repository.Get("own-active")!.Status);
        Assert.Equal(WriteRefusal.AccountChangedStep, Assert.Single(fixture.C5ControlAudits()).GetProperty("refusedAt").GetString());
        C9AssertTheControlRow(fixture, C5Owner, C9OperatorAddress);
    }

    // A signed-in account whose name throws when read: the control is refused - no owner can be named - nothing escapes the
    // handler, the job is untouched, and its row names no account rather than the page-opener.
    [Fact]
    public async Task C9AJobControlByAnAccountWhoseNameThrows_IsRefusedAsItWouldBe_AndNamesNoAccount()
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C5Page(fixture, progress);
        repository.Insert(C5Job("own-active"));
        C9OpenedByAnotherAccount(page, noCircuitAddress: false);
        SetPageProperty(page, "AuthStateProvider", C5Authentication(new ClaimsPrincipal(new C9NameThrowingIdentity())));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: true));

        await C5Invoke(page, "ChangeOwnedJob", "own-active", false);

        Assert.Equal(BulkJobStatus.Queued, repository.Get("own-active")!.Status);
        C9AssertTheControlRow(fixture, null, ClickActorCases.CircuitAddress);
    }

    // ---- a replace's refusals ----

    // With no circuit address, a replace refused at its first ask is recorded and mailed with the address of the account
    // that ask read; one that read no account says Unknown - never the page-opener's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C9AReplaceRefusedAtItsFirstAsk_WithNoCircuitAddress_CarriesTheAddressOfTheAccountTheAskRead(bool readNoAccount)
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C9ReplacePage(fixture, progress);
        C9OpenedByAnotherAccount(page, noCircuitAddress: true);
        SetPageProperty(page, "AuthStateProvider", C5Authentication(readNoAccount ? C9NoAccount() : C9Operator()));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: false));

        await InvokeReplace(page);

        Assert.Empty(repository.GetActive());
        ClickActorCases.AssertEveryRecordNames(fixture.C2Audits("Comms10k_Replace"), fixture.Email,
            readNoAccount ? null : C5Owner, readNoAccount ? "Unknown" : C9OperatorAddress);
    }

    // The enqueue's ask refuses because the circuit came to hold another account after the click's first ask: the refusal
    // is recorded and mailed under the account that clicked, with its address, and nothing is queued.
    [Fact]
    public async Task C9AReplaceRefusedAtTheEnqueue_AfterTheAccountChanged_IsRecordedUnderTheAccountThatClicked()
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C9ReplacePage(fixture, progress);
        C9OpenedByAnotherAccount(page, noCircuitAddress: true);
        SetPageProperty(page, "AuthStateProvider", C9ChangingAccount(C9Operator(), C9Operator(C9Other, C5OtherAccountSid)));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: true));

        await InvokeReplace(page);

        Assert.Empty(repository.GetActive());
        Assert.Equal(WriteRefusal.AccountChangedStep, Assert.Single(fixture.C2Audits("Comms10k_Replace")).GetProperty("refusedAt").GetString());
        ClickActorCases.AssertEveryRecordNames(fixture.C2Audits("Comms10k_Replace"), fixture.Email, C5Owner, C9OperatorAddress);
    }

    // A signed-in account whose name throws when read: the replace is refused - no owner can be named - nothing escapes the
    // handler, nothing is queued, and its row and mail name no account rather than the page-opener.
    [Fact]
    public async Task C9AReplaceByAnAccountWhoseNameThrows_IsRefusedAsItWouldBe_AndNamesNoAccount()
    {
        using var fixture = new Fixture();
        using var progress = new ActivityProgressService();
        var (page, repository) = C9ReplacePage(fixture, progress);
        C9OpenedByAnotherAccount(page, noCircuitAddress: false);
        SetPageProperty(page, "AuthStateProvider", C5Authentication(new ClaimsPrincipal(new C9NameThrowingIdentity())));
        SetPageProperty(page, "AuthorizationService", C9Policies(allowed: true));

        await InvokeReplace(page);

        Assert.Empty(repository.GetActive());
        ClickActorCases.AssertEveryRecordNames(fixture.C2Audits("Comms10k_Replace"), fixture.Email, null, ClickActorCases.CircuitAddress);
    }
}
