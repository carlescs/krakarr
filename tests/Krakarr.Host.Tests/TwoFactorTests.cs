using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Krakarr.Host.Auth.TwoFactor;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Host.Tests;

public sealed class TotpTests
{
    private static readonly byte[] RfcSecret = "12345678901234567890"u8.ToArray();

    /// <summary>The SHA-1 test vectors of RFC 6238, cut to six digits.</summary>
    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1111111111, "050471")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    [InlineData(20000000000, "353130")]
    public void Matches_the_rfc_test_vectors(long seconds, string code) =>
        Assert.Equal(code, Totp.Code(RfcSecret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(seconds))));

    [Fact]
    public void Accepts_one_step_of_drift_and_no_code_twice()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var step = Totp.StepAt(now);
        foreach (var offset in new[] { -1, 0, 1 }) Assert.Equal(step + offset, Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step + offset), 0, now));
        foreach (var offset in new[] { -2, 2 }) Assert.Null(Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step + offset), 0, now));
        Assert.Null(Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step), step, now));
        Assert.Null(Totp.Verify(RfcSecret, "", 0, now));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Encodes_base32(string text, string expected) => Assert.Equal(expected, Totp.ToBase32(Encoding.ASCII.GetBytes(text)));

    [Fact]
    public void Escapes_names_in_the_app_address() => Assert.Equal(
        "otpauth://totp/Home%20%20NAS:a%26b?secret=MZXW6&issuer=Home%20%20NAS&algorithm=SHA1&digits=6&period=30",
        Totp.Uri("foo"u8.ToArray(), "Home: NAS", "a&b"));
}

/// <summary>Host with a controllable clock, so tests can move on to the next code.</summary>
public sealed class TwoFactorSqliteFactory : KrakarrFactory
{
    public ManualTimeProvider Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
    }
}

public sealed class TwoFactorPostgresFactory(Postgres.PostgresServer server) : Postgres.PostgresKrakarrFactory(server)
{
    public ManualTimeProvider Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
    }
}

public abstract class TwoFactorTests(KrakarrFactory factory, ManualTimeProvider clock)
{
    // Generated, so no credential is written in the source.
    private static readonly string Password = Guid.NewGuid().ToString();
    private static readonly string OtherPassword = Guid.NewGuid().ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient NewClient() => factory.CreateClient(new() { HandleCookies = true });

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password, string? code = null) =>
        client.PostAsJsonAsync("/api/v1/auth/login", new { username, password, code }, Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res) => await res.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private async Task<HttpClient> AdminAsync()
    {
        var client = NewClient();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", Ct);
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        var res = await client.PostAsJsonAsync(url, new { username = "admin", password = Password, setupToken = KrakarrFactory.TestSetupToken }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        return client;
    }

    /// <summary>Creates a user and signs them in.</summary>
    private async Task<(HttpClient Client, int Id)> UserAsync(string username)
    {
        var created = await (await AdminAsync()).PostAsJsonAsync("/api/v1/users", new { username, password = Password, role = "User" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var client = NewClient();
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(client, username, Password)).StatusCode);
        return (client, (await JsonAsync(created)).GetProperty("id").GetInt32());
    }

    private string Code(byte[] secret) => Totp.Code(secret, Totp.StepAt(clock.GetUtcNow()));

    /// <summary>Moves on to a code that wasn't used yet.</summary>
    private string NextCode(byte[] secret)
    {
        clock.Advance(TimeSpan.FromSeconds(Totp.PeriodSeconds));
        return Code(secret);
    }

    private static byte[] FromBase32(string text)
    {
        var bits = string.Concat(text.Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        return [.. bits.Chunk(8).Where(b => b.Length == 8).Select(b => Convert.ToByte(new string(b), 2))];
    }

    private async Task<(byte[] Secret, string[] RecoveryCodes)> TurnOnAsync(HttpClient client)
    {
        var setup = await client.PostAsJsonAsync("/api/v1/auth/two-factor/setup", new { currentPassword = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.True(setup.Headers.CacheControl?.NoStore);
        var json = await JsonAsync(setup);
        var secret = FromBase32(json.GetProperty("key").GetString()!);
        var enabled = await client.PostAsJsonAsync("/api/v1/auth/two-factor/enable", new { token = json.GetProperty("token").GetString(), code = Code(secret) }, Ct);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        return (secret, [.. (await JsonAsync(enabled)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)]);
    }

    private static async Task AssertInvalidAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var json = await JsonAsync(res);
        Assert.Equal("Invalid username, password or code", json.GetProperty("detail").GetString());
        Assert.False(json.TryGetProperty("twoFactorRequired", out _));
    }

    [Fact]
    public async Task Turns_on_after_a_code_confirms_it_and_signs_out_other_sessions()
    {
        var (client, id) = await UserAsync("turn-on");
        var other = NewClient();
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(other, "turn-on", Password)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/v1/auth/two-factor/setup", new { currentPassword = OtherPassword }, Ct)).StatusCode);
        var setup = await JsonAsync(await client.PostAsJsonAsync("/api/v1/auth/two-factor/setup", new { currentPassword = Password }, Ct));
        var key = setup.GetProperty("key").GetString()!;
        var token = setup.GetProperty("token").GetString();
        Assert.Contains($"secret={key}", setup.GetProperty("uri").GetString());
        Assert.True(setup.GetProperty("qr").GetProperty("size").GetInt32() > 20);

        // Not on until confirmed: a wrong code, or someone else's setup, changes nothing.
        var secret = FromBase32(key);
        var wrong = Code(secret) == "000000" ? "000001" : "000000";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/two-factor/enable", new { token, code = wrong }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await (await AdminAsync()).PostAsJsonAsync("/api/v1/auth/two-factor/enable", new { token, code = Code(secret) }, Ct)).StatusCode);
        Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/two-factor", Ct)).GetProperty("enabled").GetBoolean());

        var enabled = await client.PostAsJsonAsync("/api/v1/auth/two-factor/enable", new { token, code = Code(secret) }, Ct);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        var codes = (await JsonAsync(enabled)).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(TwoFactorService.RecoveryCodeCount, codes.Distinct().Count());

        var status = await client.GetStringAsync("/api/v1/auth/two-factor", Ct);
        Assert.Contains("\"enabled\":true", status);
        Assert.Contains("\"recoveryCodesLeft\":10", status);
        Assert.DoesNotContain(key, status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/v1/movies", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync("/api/v1/auth/two-factor/setup", new { currentPassword = Password }, Ct)).StatusCode);

        // Neither the key nor the recovery codes can be read from the database.
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var stored = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct)).TotpSecret!;
        Assert.DoesNotContain(key, stored);
        Assert.DoesNotContain(Convert.ToBase64String(secret), stored);
        Assert.All(await db.UserRecoveryCodes.AsNoTracking().Where(c => c.UserId == id).ToListAsync(Ct), c => Assert.Equal(32, c.CodeHash.Length));
    }

    [Fact]
    public async Task Asks_for_a_code_and_never_says_whether_the_password_was_right()
    {
        var (owner, _) = await UserAsync("asks");
        var (secret, _) = await TurnOnAsync(owner);
        var client = NewClient();

        // The same answer for the right and a wrong password, however often: no lockout gives it away either.
        var right = await LoginAsync(client, "asks", Password);
        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
        Assert.True((await JsonAsync(right)).GetProperty("twoFactorRequired").GetBoolean());
        for (var i = 0; i < 6; i++)
        {
            var wrong = await LoginAsync(client, "asks", OtherPassword);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.True((await JsonAsync(wrong)).GetProperty("twoFactorRequired").GetBoolean());
        }

        var code = NextCode(secret);
        await AssertInvalidAsync(await LoginAsync(client, "asks", OtherPassword, code));
        await AssertInvalidAsync(await LoginAsync(client, "asks", Password, code == "000000" ? "000001" : "000000"));
        Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", Ct)).GetProperty("authenticated").GetBoolean());

        // The wrong password didn't use the code up; signing in does.
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(client, "asks", Password, $"{code[..3]} {code[3..]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/movies", Ct)).StatusCode);
        await AssertInvalidAsync(await LoginAsync(NewClient(), "asks", Password, code));
    }

    [Fact]
    public async Task The_code_that_turned_it_on_cant_sign_in()
    {
        var (owner, _) = await UserAsync("confirm-code");
        var (secret, _) = await TurnOnAsync(owner);
        await AssertInvalidAsync(await LoginAsync(NewClient(), "confirm-code", Password, Code(secret)));
    }

    [Fact]
    public async Task One_code_signs_in_only_one_of_two_simultaneous_requests()
    {
        var (owner, _) = await UserAsync("race");
        var (secret, recovery) = await TurnOnAsync(owner);
        foreach (var code in new[] { NextCode(secret), recovery[0] })
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => LoginAsync(NewClient(), "race", Password, code)));
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task Wrong_codes_lock_the_username()
    {
        var (owner, _) = await UserAsync("guessed");
        var (secret, _) = await TurnOnAsync(owner);
        for (var i = 0; i < 5; i++) await AssertInvalidAsync(await LoginAsync(NewClient(), "guessed", Password, "not-it"));

        var code = NextCode(secret); // 30 seconds later the first lockout has just ended
        await AssertInvalidAsync(await LoginAsync(NewClient(), "guessed", Password, "not-it"));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(NewClient(), "guessed", Password, code)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(NewClient(), "guessed", Password)).StatusCode);
        // A session can't be used to keep guessing.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await owner.PostAsJsonAsync("/api/v1/auth/two-factor/disable", new { code }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Recovery_codes_work_once_and_can_be_replaced()
    {
        var (owner, _) = await UserAsync("recovers");
        var (secret, codes) = await TurnOnAsync(owner);
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "recovers", Password, codes[0].ToLowerInvariant())).StatusCode);
        await AssertInvalidAsync(await LoginAsync(NewClient(), "recovers", Password, codes[0]));
        Assert.Equal(9, (await owner.GetFromJsonAsync<JsonElement>("/api/v1/auth/two-factor", Ct)).GetProperty("recoveryCodesLeft").GetInt32());

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/v1/auth/two-factor/recovery-codes", new { }, Ct)).StatusCode);
        var replaced = await owner.PostAsJsonAsync("/api/v1/auth/two-factor/recovery-codes", new { code = NextCode(secret) }, Ct);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var fresh = (await JsonAsync(replaced)).GetProperty("recoveryCodes")[0].GetString();
        await AssertInvalidAsync(await LoginAsync(NewClient(), "recovers", Password, codes[1]));
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "recovers", Password, fresh)).StatusCode);
    }

    [Fact]
    public async Task Recovery_codes_still_work_when_the_key_cant_be_read()
    {
        var (owner, id) = await UserAsync("lost-keys");
        var (secret, codes) = await TurnOnAsync(owner);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Users.Where(u => u.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpSecret, "unreadable"), Ct);
        }

        await AssertInvalidAsync(await LoginAsync(NewClient(), "lost-keys", Password, NextCode(secret)));
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "lost-keys", Password, codes[0])).StatusCode);
    }

    [Theory]
    [InlineData("off-password", false)]
    [InlineData("off-code", true)]
    public async Task Turning_it_off_needs_the_password_or_a_code(string username, bool withCode)
    {
        var (owner, _) = await UserAsync(username);
        var (secret, _) = await TurnOnAsync(owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/v1/auth/two-factor/disable", new { }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/v1/auth/two-factor/disable", new { code = "nope" }, Ct)).StatusCode);

        object body = withCode ? new { code = NextCode(secret) } : new { currentPassword = Password };
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync("/api/v1/auth/two-factor/disable", body, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), username, Password)).StatusCode);
        Assert.Equal(0, (await owner.GetFromJsonAsync<JsonElement>("/api/v1/auth/two-factor", Ct)).GetProperty("recoveryCodesLeft").GetInt32());
    }

    [Fact]
    public async Task Admins_reset_it_for_others_only()
    {
        var (user, id) = await UserAsync("lost-phone");
        await TurnOnAsync(user);
        var admin = await AdminAsync();

        async Task<JsonElement> EntryAsync(string name) =>
            (await admin.GetFromJsonAsync<JsonElement>("/api/v1/users", Ct)).EnumerateArray().Single(u => u.GetProperty("username").GetString() == name);

        Assert.True((await EntryAsync("lost-phone")).GetProperty("twoFactorEnabled").GetBoolean());
        var ownId = (await EntryAsync("admin")).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/users/{ownId}/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.DeleteAsync($"/api/v1/users/{id}/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/api/v1/users/99999/two-factor", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/users/{id}/two-factor", Ct)).StatusCode);
        Assert.False((await EntryAsync("lost-phone")).GetProperty("twoFactorEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync("/api/v1/movies", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "lost-phone", Password)).StatusCode);
    }

    [Fact]
    public async Task A_password_reset_keeps_the_second_factor()
    {
        var (user, id) = await UserAsync("reset-password");
        await TurnOnAsync(user);
        var body = new { username = "reset-password", role = "User", password = OtherPassword };
        Assert.Equal(HttpStatusCode.OK, (await (await AdminAsync()).PutAsJsonAsync($"/api/v1/users/{id}", body, Ct)).StatusCode);
        Assert.True((await JsonAsync(await LoginAsync(NewClient(), "reset-password", OtherPassword))).GetProperty("twoFactorRequired").GetBoolean());
    }

    /// <summary>What a start does with the reset file.</summary>
    private async Task ResetWithFileAsync(string username)
    {
        await File.WriteAllTextAsync(Path.Combine(factory.ConfigDirectory, TwoFactorResetFile.FileName), username + "\n", Ct);
        await using var scope = factory.Services.CreateAsyncScope();
        await TwoFactorResetFile.ApplyAsync(factory.Services.GetRequiredService<KrakarrPaths>(),
            scope.ServiceProvider.GetRequiredService<TwoFactorService>(), NullLogger.Instance, Ct);
    }

    [Fact]
    public async Task A_file_in_the_config_folder_resets_it_once()
    {
        var (owner, _) = await UserAsync("locked-out");
        await TurnOnAsync(owner);
        var path = Path.Combine(factory.ConfigDirectory, TwoFactorResetFile.FileName);

        await ResetWithFileAsync("somebody-else");
        Assert.False(File.Exists(path));
        Assert.True((await JsonAsync(await LoginAsync(NewClient(), "locked-out", Password))).GetProperty("twoFactorRequired").GetBoolean());

        await ResetWithFileAsync("Locked-Out");
        Assert.False(File.Exists(path));
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "locked-out", Password)).StatusCode);
    }

    [Fact]
    public async Task Passkeys_sign_in_without_a_code()
    {
        var (owner, _) = await UserAsync("passkey-user");
        await TurnOnAsync(owner);
        using var key = new SoftwareAuthenticator();
        await AddPasskeyAsync(owner, key);

        var client = NewClient();
        Assert.Equal(HttpStatusCode.NoContent, (await PasskeyLoginAsync(client, key)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/movies", Ct)).StatusCode);
    }

    private static async Task<int> AddPasskeyAsync(HttpClient client, SoftwareAuthenticator key)
    {
        var options = await JsonAsync(await client.PostAsJsonAsync("/api/v1/auth/passkeys/register/options", new { currentPassword = Password }, Ct));
        key.UserHandle = Auth.Passkeys.WebAuthn.FromBase64Url(options.GetProperty("user").GetProperty("id").GetString());
        var added = await client.PostAsJsonAsync("/api/v1/auth/passkeys", key.RegistrationRequest("Phone", options.GetProperty("challenge").GetString()!), Ct);
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        return (await JsonAsync(added)).GetProperty("id").GetInt32();
    }

    private static async Task<HttpResponseMessage> PasskeyLoginAsync(HttpClient client, SoftwareAuthenticator key)
    {
        var challenge = (await JsonAsync(await client.PostAsync("/api/v1/auth/passkeys/login/options", null, Ct))).GetProperty("challenge").GetString()!;
        return await client.PostAsJsonAsync("/api/v1/auth/passkeys/login", key.SignInRequest(challenge), Ct);
    }

    private static Task<HttpResponseMessage> SetPasswordSignInAsync(HttpClient client, bool enabled, string? currentPassword) =>
        client.PutAsJsonAsync("/api/v1/auth/password-sign-in", new { enabled, currentPassword }, Ct);

    private static async Task<bool> PasswordSignInAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/password-sign-in", Ct)).GetProperty("enabled").GetBoolean();

    [Fact]
    public async Task Password_sign_in_can_be_turned_off_once_there_is_a_passkey()
    {
        var (owner, _) = await UserAsync("passkey-only");
        var elsewhere = NewClient();
        await LoginAsync(elsewhere, "passkey-only", Password);
        Assert.Equal(HttpStatusCode.Conflict, (await SetPasswordSignInAsync(owner, false, Password)).StatusCode);

        using var phone = new SoftwareAuthenticator();
        var phoneId = await AddPasskeyAsync(owner, phone);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetPasswordSignInAsync(owner, false, OtherPassword)).StatusCode);
        Assert.True(await PasswordSignInAsync(owner));
        Assert.Equal(HttpStatusCode.NoContent, (await SetPasswordSignInAsync(owner, false, Password)).StatusCode);
        Assert.False(await PasswordSignInAsync(owner));
        Assert.Equal(HttpStatusCode.Unauthorized, (await elsewhere.GetAsync("/api/v1/movies", Ct)).StatusCode);

        // The right password is answered exactly like a wrong one.
        var right = await LoginAsync(NewClient(), "passkey-only", Password);
        var wrong = await LoginAsync(NewClient(), "passkey-only", OtherPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
        Assert.Equal((await JsonAsync(wrong)).GetProperty("detail").GetString(), (await JsonAsync(right)).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await PasskeyLoginAsync(NewClient(), phone)).StatusCode);

        // The last passkey is the only way in.
        Assert.Equal(HttpStatusCode.Conflict, (await owner.DeleteAsync($"/api/v1/auth/passkeys/{phoneId}", Ct)).StatusCode);
        using var laptop = new SoftwareAuthenticator();
        var laptopId = await AddPasskeyAsync(owner, laptop);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/auth/passkeys/{phoneId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync($"/api/v1/auth/passkeys/{phoneId}", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await SetPasswordSignInAsync(owner, true, Password)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "passkey-only", Password)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/auth/passkeys/{laptopId}", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_code_doesnt_get_around_password_sign_in_being_off()
    {
        var (owner, _) = await UserAsync("both-factors");
        var (secret, _) = await TurnOnAsync(owner);
        using var key = new SoftwareAuthenticator();
        await AddPasskeyAsync(owner, key);
        Assert.Equal(HttpStatusCode.NoContent, (await SetPasswordSignInAsync(owner, false, Password)).StatusCode);
        await AssertInvalidAsync(await LoginAsync(NewClient(), "both-factors", Password, NextCode(secret)));
    }

    [Fact]
    public async Task A_password_reset_or_the_reset_file_allows_password_sign_in_again()
    {
        var (owner, id) = await UserAsync("lost-passkey");
        using var key = new SoftwareAuthenticator();
        await AddPasskeyAsync(owner, key);
        await SetPasswordSignInAsync(owner, false, Password);
        await ResetWithFileAsync("lost-passkey");
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(owner, "lost-passkey", Password)).StatusCode);

        await SetPasswordSignInAsync(owner, false, Password);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(NewClient(), "lost-passkey", Password)).StatusCode);
        var body = new { username = "lost-passkey", role = "User", password = OtherPassword };
        Assert.Equal(HttpStatusCode.OK, (await (await AdminAsync()).PutAsJsonAsync($"/api/v1/users/{id}", body, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await LoginAsync(NewClient(), "lost-passkey", OtherPassword)).StatusCode);
    }

    [Fact]
    public async Task Staff_need_a_second_factor_when_it_is_required()
    {
        var (bossClient, bossId) = await UserAsync("boss");
        var (managerClient, managerId) = await UserAsync("keeper");
        var admin = await AdminAsync();
        await admin.PutAsJsonAsync($"/api/v1/users/{bossId}", new { username = "boss", role = "Admin" }, Ct);
        await admin.PutAsJsonAsync($"/api/v1/users/{managerId}", new { username = "keeper", role = "Manager" }, Ct);

        static async Task<(string? Role, bool Required)> StatusAsync(HttpClient client)
        {
            var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", Ct);
            return (status.GetProperty("role").GetString(), status.GetProperty("secondFactorRequired").GetBoolean());
        }

        static Task<HttpResponseMessage> RequireAsync(HttpClient client, bool required) => client.PutAsJsonAsync("/api/v1/settings/general",
            new { instanceName = "Krakarr", allowApiKeyInFeedUrl = true, requireSecondFactorForStaff = required }, Ct);

        // Not without one of your own: that would take your access away.
        Assert.Equal(HttpStatusCode.BadRequest, (await RequireAsync(bossClient, true)).StatusCode);
        await TurnOnAsync(bossClient);
        Assert.Equal(HttpStatusCode.OK, (await RequireAsync(bossClient, true)).StatusCode);
        try
        {
            Assert.Equal(("Admin", false), await StatusAsync(bossClient));

            // A passkey next to a working password isn't enough.
            using var key = new SoftwareAuthenticator();
            await AddPasskeyAsync(managerClient, key);
            await PasskeyLoginAsync(managerClient, key);
            Assert.Equal(("User", true), await StatusAsync(managerClient));
            Assert.Equal(HttpStatusCode.OK, (await managerClient.GetAsync("/api/v1/movies", Ct)).StatusCode);
            var refused = await managerClient.GetAsync("/api/v1/downloads", Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("second factor", (await JsonAsync(refused)).GetProperty("detail").GetString());

            Assert.Equal(HttpStatusCode.NoContent, (await SetPasswordSignInAsync(managerClient, false, Password)).StatusCode);
            Assert.Equal(("Manager", false), await StatusAsync(managerClient));
            Assert.Equal(HttpStatusCode.OK, (await managerClient.GetAsync("/api/v1/downloads", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SetPasswordSignInAsync(managerClient, true, Password)).StatusCode);
            Assert.Equal(("User", true), await StatusAsync(managerClient));

            await TurnOnAsync(managerClient);
            Assert.Equal(("Manager", false), await StatusAsync(managerClient));

            // Plain users aren't asked, and an admin without one can't manage users or settings.
            Assert.Equal(("User", true), await StatusAsync(admin));
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/users", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await RequireAsync(admin, false)).StatusCode);
        }
        finally
        {
            await RequireAsync(bossClient, false);
        }

        Assert.Equal(("Admin", false), await StatusAsync(admin));
    }

    [Fact]
    public async Task Needs_a_signed_in_user() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await NewClient().GetAsync("/api/v1/auth/two-factor", Ct)).StatusCode);
}

public sealed class TwoFactorSqliteTests(TwoFactorSqliteFactory factory) : TwoFactorTests(factory, factory.Clock), IClassFixture<TwoFactorSqliteFactory>;

public sealed class TwoFactorPostgresTests : TwoFactorTests, IClassFixture<TwoFactorPostgresFactory>
{
    public TwoFactorPostgresTests(TwoFactorPostgresFactory factory)
        : base(factory, factory.Clock) => factory.SkipIfUnavailable();
}
