using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// A page's own authorisation check, held: the first ask of the page's policy does not answer until the test releases it,
/// granted or refused, as a policy decision waiting for the directory does. Every other ask - a second policy the page
/// reads as it opens, a handler's own check - is granted, so only the page's guard can stop a handler while the verdict
/// is held or after it refused.
/// </summary>
internal sealed class HeldPageVerdict
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly TaskCompletionSource<AuthorizationResult> _verdict = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _policy;
    private int _held;

    public HeldPageVerdict(string policy)
    {
        _policy = policy;
        Authorization = Substitute.For<IAuthorizationService>();
        Authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(call =>
            {
                var asked = call.ArgAt<string>(2);
                lock (Asked)
                    Asked.Add(asked);
                return asked == _policy && Interlocked.Exchange(ref _held, 1) == 0
                    ? _verdict.Task
                    : Task.FromResult(AuthorizationResult.Success());
            });
        AuthState = Substitute.For<AuthenticationStateProvider>();
        AuthState.GetAuthenticationStateAsync().Returns(_ => Task.FromResult(new AuthenticationState(Operator)));
    }

    /// <summary>The signed-in operator the page reads.</summary>
    public ClaimsPrincipal Operator { get; } = RecheckBeforeWriteHarness.SignedIn(RecheckBeforeWriteHarness.Operator, RecheckBeforeWriteHarness.OperatorSid);

    public IAuthorizationService Authorization { get; }

    public AuthenticationStateProvider AuthState { get; }

    /// <summary>Every policy asked, in order.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>Where the page navigated.</summary>
    public RecordingNavigation Navigation { get; private set; } = new("");

    /// <summary>Sets the page's authentication state, authorization service and navigation to this verdict's.</summary>
    public void Inject(object page, string route)
    {
        Navigation = new RecordingNavigation(route);
        Property(page, "AuthStateProvider")!.SetValue(page, AuthState);
        Property(page, "AuthorizationService")!.SetValue(page, Authorization);
        Property(page, "Navigation")?.SetValue(page, Navigation);
    }

    // The page's own injected property, found on the page's type or the page type a test subclasses.
    private static PropertyInfo? Property(object page, string name)
    {
        for (var type = page.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetProperty(name, PrivateInstance | BindingFlags.DeclaredOnly) is { } property)
                return property;
        }

        return null;
    }

    /// <summary>Runs the page's <c>OnInitializedAsync</c> as the renderer starts it: up to the held check, and no further.</summary>
    public static Task Open(object page)
    {
        var opening = (Task)page.GetType().GetMethod("OnInitializedAsync", PrivateInstance, Type.EmptyTypes)!.Invoke(page, null)!;
        Assert.False(opening.IsCompleted, "the page's check was not held: it finished before its verdict was released");
        return opening;
    }

    /// <summary>The page's check answers.</summary>
    public void Release(bool granted) =>
        _verdict.SetResult(granted ? AuthorizationResult.Success() : AuthorizationResult.Failed());

    internal sealed class RecordingNavigation : NavigationManager
    {
        public RecordingNavigation(string route) => Initialize("https://example.test/", "https://example.test/" + route);

        public List<string> Visited { get; } = [];

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
            Visited.Add(uri);
            Uri = ToAbsoluteUri(uri).ToString();
        }
    }
}
