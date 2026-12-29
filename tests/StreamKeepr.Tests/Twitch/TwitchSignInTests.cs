using StreamKeepr.Infrastructure.Storage;
using System.Net;
using AspNet.Security.OAuth.Twitch;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Tests.Hosting;

namespace StreamKeepr.Tests.Twitch;

public sealed class TwitchSignInTests
{
    [Fact]
    public void Twitch_handler_uses_the_admin_callback_without_scopes_or_saved_tokens()
    {
        using var harness = new AdminAuthHarness();

        var options = GetTwitchOptions(harness);

        Assert.Equal("/signin-twitch", options.CallbackPath.ToString());
        Assert.Equal("test-client-id", options.ClientId);
        Assert.Equal("test-client-secret", options.ClientSecret);
        Assert.Empty(options.Scope);
        Assert.False(options.SaveTokens);
    }

    [Fact]
    public void Cookie_scheme_uses_the_admin_session_settings()
    {
        using var harness = new AdminAuthHarness();

        var options = GetCookieOptions(harness);

        Assert.Equal("sk-auth", options.Cookie.Name);
        Assert.True(options.Cookie.HttpOnly);
        Assert.Equal(SameSiteMode.Lax, options.Cookie.SameSite);
        Assert.Equal(CookieSecurePolicy.SameAsRequest, options.Cookie.SecurePolicy);
        Assert.Equal(TimeSpan.FromDays(7), options.ExpireTimeSpan);
        Assert.True(options.SlidingExpiration);
        Assert.Equal("/api/auth/twitch/login", options.LoginPath.ToString());
        Assert.Equal("/api/auth/logout", options.LogoutPath.ToString());
    }

    [Fact]
    public async Task Login_challenges_Twitch_with_the_callback_and_no_scopes()
    {
        using var harness = new AdminAuthHarness();

        var result = await harness.SignInAsync("/settings?tab=twitch");

        Assert.Equal(HttpStatusCode.Redirect, result.ChallengeStatus);
        var query = QueryHelpers.ParseQuery(new Uri(result.AuthorizeUrl).Query);
        Assert.Equal("https://localhost/signin-twitch", query["redirect_uri"].ToString());
        Assert.Equal("test-client-id", query["client_id"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        Assert.True(string.IsNullOrEmpty(query["scope"].ToString()));
    }

    [Fact]
    public async Task Allowed_sign_in_saves_the_admin_token_and_issues_the_cookie()
    {
        using var harness = new AdminAuthHarness(
            login: "allowed_login",
            overrides: AdminAuthTestSettings.Allowlist("allowed_login"));

        var result = await harness.SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, result.CallbackStatus);
        Assert.Equal("/", result.CallbackLocation);

        var token = Assert.Single(harness.Store.SavedTokens);
        Assert.Equal("allowed_login", token.Login);
        Assert.Equal(TwitchOAuthStub.AccessToken, token.AccessToken);
        Assert.Equal(TwitchOAuthStub.RefreshToken, token.RefreshToken);
        Assert.Equal(AdminAuthHarness.Start.AddHours(1), token.ExpiresAt);

        Assert.NotNull(result.AuthCookie);
        var attributes = GetCookieAttributes(result.AuthCookie);
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=lax", attributes);
        Assert.Contains("secure", attributes);

        var ticket = DecryptTicket(harness, result.AuthCookieValue!);
        Assert.Equal(AdminAuthHarness.Start.AddDays(7), ticket.Properties.ExpiresUtc);

        // Viewing state is kept by the Twitch user id, never the login (ADR-0025).
        Assert.Equal(Viewer.Person("123456"), Viewer.Of(ticket.Principal));

        Assert.DoesNotContain(result.SetCookies,
            cookie => cookie.Contains(TwitchOAuthStub.AccessToken, StringComparison.Ordinal));
        Assert.DoesNotContain(result.SetCookies,
            cookie => cookie.Contains(TwitchOAuthStub.RefreshToken, StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Factory.Logs.Messages,
            message => message.Contains(TwitchOAuthStub.AccessToken, StringComparison.Ordinal)
                || message.Contains(TwitchOAuthStub.RefreshToken, StringComparison.Ordinal));
        Assert.Equal(2, harness.Stub.Requests.Count);
    }

    [Fact]
    public async Task Successful_sign_in_logs_an_information_audit_with_the_login()
    {
        using var harness = new AdminAuthHarness(
            login: "Allowed_Login",
            overrides: AdminAuthTestSettings.Allowlist("allowed_login"));

        var result = await harness.SignInAsync();

        Assert.NotNull(result.AuthCookie);
        CapturedLogEntry audit = Assert.Single(
            harness.Factory.Logs.Entries,
            entry => entry.Message.Contains("Admin signed in", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, audit.Level);
        Assert.Equal("allowed_login", audit.Properties["Login"]);
    }

    [Fact]
    public async Task Rejected_sign_in_keeps_its_warning_and_logs_no_sign_in_audit()
    {
        using var harness = new AdminAuthHarness(
            login: "intruder",
            overrides: AdminAuthTestSettings.Allowlist("allowed_login"));

        var result = await harness.SignInAsync();

        Assert.Null(result.AuthCookie);
        CapturedLogEntry rejection = Assert.Single(
            harness.Factory.Logs.Entries,
            entry => entry.Message.Contains("Rejected a Twitch admin sign-in", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, rejection.Level);
        Assert.DoesNotContain(
            harness.Factory.Logs.Entries,
            entry => entry.Message.Contains("Admin signed in", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "/")]
    [InlineData("/settings?tab=twitch", "/settings?tab=twitch")]
    [InlineData("http://localhost/settings", "/")]
    [InlineData("https://evil.example/steal", "/")]
    [InlineData("//evil.example/steal", "/")]
    [InlineData("/\\evil.example/steal", "/")]
    public async Task Sign_in_redirects_only_to_local_return_urls(string? returnUrl, string expected)
    {
        using var harness = new AdminAuthHarness();

        var result = await harness.SignInAsync(returnUrl);

        Assert.Equal(HttpStatusCode.Redirect, result.CallbackStatus);
        Assert.Equal(expected, result.CallbackLocation);
        Assert.NotNull(result.AuthCookie);
    }

    [Fact]
    public async Task Configured_allowlist_rejects_other_logins_without_a_cookie_or_token()
    {
        using var harness = new AdminAuthHarness(
            login: "intruder",
            overrides: AdminAuthTestSettings.Allowlist("allowed_login"));

        var result = await harness.SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, result.CallbackStatus);
        Assert.Equal(
            "/signin?returnUrl=%2F&authError=notAllowed&login=intruder",
            result.CallbackLocation);
        Assert.Null(result.AuthCookie);
        Assert.DoesNotContain(result.SetCookies,
            cookie => cookie.StartsWith($"{AdminAuth.CookieScheme}=", StringComparison.Ordinal));
        Assert.Empty(harness.Store.SavedTokens);
        Assert.Contains(harness.Factory.Logs.Messages,
            message => message.Contains("Rejected a Twitch admin sign-in", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Empty_allowlist_admits_any_authenticated_login()
    {
        using var harness = new AdminAuthHarness(login: "someone_else");

        var result = await harness.SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, result.CallbackStatus);
        Assert.NotNull(result.AuthCookie);
        var token = Assert.Single(harness.Store.SavedTokens);
        Assert.Equal("someone_else", token.Login);
    }

    [Fact]
    public async Task Missing_login_claim_is_rejected()
    {
        using var harness = new AdminAuthHarness(includeLogin: false);

        var result = await harness.SignInAsync();

        Assert.Equal(HttpStatusCode.Redirect, result.CallbackStatus);
        Assert.Equal(
            $"/?{AdminAuth.AuthErrorQueryKey}={AdminAuth.FailedAuthError}",
            result.CallbackLocation);
        Assert.Null(result.AuthCookie);
        Assert.Empty(harness.Store.SavedTokens);
    }

    [Fact]
    public async Task Auth_cookie_is_persistent_across_browser_sessions_until_it_expires()
    {
        // Regression: the signed ticket was issued as a session cookie (no expires/max-age),
        // forcing Twitch OAuth again in every new browser session. A persistent 7-day sliding
        // cookie re-authenticates a client only when the cookie or its ticket has expired.
        using var harness = new AdminAuthHarness(overrides: AdminAuthTestSettings.Allowlist("allowed_login"));

        var result = await harness.SignInAsync();

        Assert.NotNull(result.AuthCookieValue);
        var attributes = GetCookieAttributes(result.AuthCookie!);
        Assert.Contains(attributes, attribute => attribute.StartsWith("expires=", StringComparison.Ordinal));

        var ticket = DecryptTicket(harness, result.AuthCookieValue!);
        Assert.True(ticket.Properties.IsPersistent);
        Assert.Equal(AdminAuthHarness.Start.AddDays(7), ticket.Properties.ExpiresUtc);

        // A later request must not silently downgrade the renewed cookie to a session cookie.
        harness.Clock.Advance(TimeSpan.FromDays(4));
        using var home = await harness.GetAsync("/");
        var renewedCookie = home.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(
                cookie => cookie.StartsWith($"{AdminAuth.CookieScheme}=", StringComparison.Ordinal))
            : null;
        Assert.NotNull(renewedCookie);
        Assert.Contains(
            GetCookieAttributes(renewedCookie),
            attribute => attribute.StartsWith("expires=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Auth_cookie_from_a_new_session_authenticates_without_reauth()
    {
        // A fresh client (no correlation/antiforgery cookies, no cookie jar, no prior request in
        // this session) that carries only the persistent sk-auth cookie is authenticated.
        using var harness = new AdminAuthHarness(overrides: AdminAuthTestSettings.Allowlist("allowed_login"));
        var result = await harness.SignInAsync();
        Assert.NotNull(result.AuthCookieValue);

        using var freshClient = harness.CreateRequestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.TryAddWithoutValidation(
            "Cookie", $"{AdminAuth.CookieScheme}={result.AuthCookieValue}");
        using var response = await freshClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(
            response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [],
            cookie => cookie.StartsWith($"{AdminAuth.CookieScheme}=", StringComparison.Ordinal)
                && cookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Auth_cookie_slides_after_half_its_lifetime()
    {
        using var harness = new AdminAuthHarness(overrides: AdminAuthTestSettings.Allowlist("allowed_login"));
        var result = await harness.SignInAsync();
        Assert.NotNull(result.AuthCookieValue);

        harness.Clock.Advance(TimeSpan.FromDays(4));
        using var home = await harness.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var renewedCookie = home.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(
                cookie => cookie.StartsWith($"{AdminAuth.CookieScheme}=", StringComparison.Ordinal))
            : null;
        Assert.NotNull(renewedCookie);

        var renewedValue = renewedCookie[(AdminAuth.CookieScheme.Length + 1)..].Split(';')[0];
        var ticket = DecryptTicket(harness, renewedValue);
        Assert.Equal(AdminAuthHarness.Start.AddDays(4).AddDays(7), ticket.Properties.ExpiresUtc);
    }

    private static TwitchAuthenticationOptions GetTwitchOptions(AdminAuthHarness harness) =>
        harness.Factory.Services
            .GetRequiredService<IOptionsMonitor<TwitchAuthenticationOptions>>()
            .Get(TwitchAuthenticationDefaults.AuthenticationScheme);

    private static CookieAuthenticationOptions GetCookieOptions(AdminAuthHarness harness) =>
        harness.Factory.Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(AdminAuth.CookieScheme);

    private static string[] GetCookieAttributes(string cookieHeader) =>
        cookieHeader.Split("; ", StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(attribute => attribute.Trim().ToLowerInvariant())
            .ToArray();

    private static AuthenticationTicket DecryptTicket(AdminAuthHarness harness, string cookieValue)
    {
        var ticket = GetCookieOptions(harness).TicketDataFormat.Unprotect(cookieValue);
        Assert.NotNull(ticket);
        return ticket;
    }
}
