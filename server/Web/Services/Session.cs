using GSBC.ElvantoDisplay.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GSBC.ElvantoDisplay.Web.Services;

/// <summary>
/// Who this browser is signed in as, and the passkey ceremonies: <c>js/passkeys.js</c> asks the browser for a passkey, the
/// server (ASP.NET Core Identity) does every check. This only carries.
/// </summary>
public sealed class Session(Api api, IJSRuntime js, NavigationManager nav)
{
    private IJSObjectReference? _passkeys;
    private Task<Me>? _loading;

    public Me Me { get; private set; } = Me.SignedOut;

    /// <summary>Signed in, signed out, or permissions changed.</summary>
    public event Action? Changed;

    public bool Can(string permission) => Me.Can(permission);

    /// <summary>Who this browser is, asked of the server once per page load (and again after signing in or out).</summary>
    public Task<Me> LoadAsync() => _loading ??= Fetch();

    private async Task<Me> Fetch()
    {
        Result<Me> r = await api.GetAsync<Me>("api/account/me");
        Set(r.Value ?? Me.SignedOut);
        return Me;
    }

    private void Set(Me me)
    {
        Me = me;
        _loading = Task.FromResult(me);
        Changed?.Invoke();
    }

    /// <summary>For a page that needs a signed-in person: false (and on to the sign-in page, back here after) if there isn't one.</summary>
    public async Task<bool> RequireAsync()
    {
        if ((await LoadAsync()).SignedIn)
            return true;
        string back = "/" + nav.ToBaseRelativePath(nav.Uri);
        nav.NavigateTo($"sign-in?return={Uri.EscapeDataString(back)}", replace: true);
        return false;
    }

    /// <summary>The server said 401: the session is gone. Forget it, so the next page asks for a sign-in.</summary>
    public void Lost() => Set(Me.SignedOut);

    private async Task<IJSObjectReference> Passkeys() => _passkeys ??= await js.InvokeAsync<IJSObjectReference>("import", "./js/passkeys.js");

    public async Task<bool> SupportedAsync() => await (await Passkeys()).InvokeAsync<bool>("supported");

    /// <summary>Signs in with a passkey: the browser's own prompt (Face ID, a fingerprint or the device PIN). Null problem and false: cancelled.</summary>
    public async Task<(bool Ok, string? Problem)> SignInAsync()
    {
        Result<string> options = await api.PostForTextAsync("api/account/sign-in/options", new { });
        if (!options.Ok)
            return (false, options.Problem);
        string? credential = await (await Passkeys()).InvokeAsync<string?>("get", options.Value);
        if (credential is null)
            return (false, null);
        Result<Me> me = await api.PostAsync<Me>("api/account/sign-in", new CredentialRequest(credential));
        if (!me.Ok)
            return (false, me.Problem);
        await (await Passkeys()).InvokeVoidAsync("remember", true);
        Set(me.Value!);
        return (true, null);
    }

    /// <summary>Accepts an invitation (or the first admin's setup link): makes this person's first passkey and signs them in.</summary>
    public async Task<(bool Ok, string? Problem)> AcceptAsync(string token, string? name)
    {
        Result<string> options = await api.PostForTextAsync("api/account/invitation/options", new InvitationRequest(token, name));
        if (!options.Ok)
            return (false, options.Problem);
        string? credential = await (await Passkeys()).InvokeAsync<string?>("create", options.Value);
        if (credential is null)
            return (false, null);
        Result<Me> me = await api.PostAsync<Me>("api/account/invitation/accept", new AcceptRequest(token, name, credential));
        if (!me.Ok)
            return (false, me.Problem);
        await (await Passkeys()).InvokeVoidAsync("remember", true);
        Set(me.Value!);
        return (true, null);
    }

    /// <summary>Another passkey for the signed-in person: a laptop or phone whose passkeys don't sync with their first.</summary>
    public async Task<(bool Ok, string? Problem)> AddPasskeyAsync()
    {
        Result<string> options = await api.PostForTextAsync("api/account/passkeys/options", new { });
        if (!options.Ok)
            return (false, options.Problem);
        string? credential = await (await Passkeys()).InvokeAsync<string?>("create", options.Value);
        if (credential is null)
            return (false, null);
        Result<bool> saved = await api.PostAsync("api/account/passkeys", new CredentialRequest(credential));
        return (saved.Ok, saved.Problem);
    }

    /// <summary>See only what a role allows, until <see cref="StopViewingAsync"/>. Reloads the app so every page starts again as the role.</summary>
    public async Task<string?> ViewAsAsync(Guid roleId)
    {
        Result<bool> r = await api.PostAsync("api/account/view-as", new RoleIdRequest(roleId));
        if (r.Ok)
            nav.NavigateTo("", forceLoad: true);
        return r.Problem;
    }

    public async Task StopViewingAsync()
    {
        await api.PostAsync("api/account/view-as/stop", new { });
        nav.NavigateTo("people", forceLoad: true);
    }

    public async Task SignOutAsync()
    {
        await api.PostAsync("api/account/sign-out", new { });
        Set(Me.SignedOut);
        nav.NavigateTo("sign-in");
    }
}
