using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Cairn.Server.Hosting;
using Cairn.Server.Tests.Infrastructure;
using Cairn.Server.Vault;
using Microsoft.EntityFrameworkCore;
using static System.Net.Http.HttpMethod;
using static System.Net.HttpStatusCode;

namespace Cairn.Server.Tests;

public sealed partial class PersonalVaultTests
{
    private async Task<string> PairDevice(string kind, string client)
    {
        var code = (await live.JsonAsync(Post, "/v1/auth/pairing-codes", Created, new { targetKind = kind }))
            .GetProperty("code").GetString()!;
        using var anonymous = new HttpClient { BaseAddress = live.Client.BaseAddress };
        using var grant = await anonymous.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:cairn:params:oauth:grant-type:pairing_code", ["client_id"] = client,
            ["pairing_code"] = code, ["scope"] = "cairn.read cairn.write",
        }), Ct);
        return (await LiveCairn.ReadJsonAsync(grant, OK)).GetProperty("access_token").GetString()!;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Cli(string token, HttpMethod method, string path,
        object? body = null, int? revision = null, Action<HttpRequestMessage>? tweak = null)
    {
        using var client = new HttpClient { BaseAddress = live.Client.BaseAddress };
        using var request = new HttpRequestMessage(method, "/v1/vault/cli/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method != Get) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (revision != null) request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{revision}\""));
        if (body != null) request.Content = JsonContent.Create(body);
        tweak?.Invoke(request);
        using var response = await client.SendAsync(request, Ct);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var data = await response.Content.ReadAsByteArrayAsync(Ct);
        return (response.StatusCode, data.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(data));
    }

    private async Task<JsonElement> CliOk(string token, HttpMethod method, string path, object? body = null, int? revision = null)
    {
        var (status, json) = await Cli(token, method, path, body, revision);
        Assert.True(status == OK, $"{method} {path} expected OK, got {status} {json}");
        return json;
    }

    private async Task AssertCliDenied(string token, string code, HttpStatusCode status = Forbidden)
    {
        var (actual, body) = await Cli(token, Get, "status");
        Assert.Equal(status, actual);
        if (code != "") Assert.Equal(code, body.GetProperty("code").GetString());
    }

    private async Task<Guid> CliDevice() => (await Call(Get, "cli-grants")).EnumerateArray().Single()
        .GetProperty("authorizationId").GetGuid();

    private async Task GrantCli(string passphrase, Guid device, int minutes = 60)
    {
        var challengeId = (await Call(Post, "challenges", new { action = "cli_grant", device, durationMinutes = minutes }))
            .GetProperty("challengeId").GetGuid();
        await Call(Post, "cli-grants", new { device, durationMinutes = minutes + 1, challengeId, passphrase }, PreconditionRequired);
        challengeId = (await Call(Post, "challenges", new { action = "cli_grant", device, durationMinutes = minutes }))
            .GetProperty("challengeId").GetGuid();
        await Call(Post, "cli-grants", new { device, durationMinutes = minutes, challengeId, passphrase = "wrong-passphrase" },
            BadRequest);
        challengeId = (await Call(Post, "challenges", new { action = "cli_grant", device, durationMinutes = minutes }))
            .GetProperty("challengeId").GetGuid();
        await Call(Post, "cli-grants", new { device, durationMinutes = minutes, challengeId, passphrase }, NoContent);
    }

    [Fact]
    public async Task CliGrantManagesImportsAndComparesWithoutValues()
    {
        await using var database = await postgres.RentEmptyDatabaseAsync(Ct);
        var root = Directory.CreateTempSubdirectory("cairn-vault-cli-");
        var path = Path.Combine(root.FullName, "data");
        var passphrase = RandomText();
        var first = RandomText();
        var second = RandomText();
        var third = RandomText();
        try
        {
            await using var server = live = await LiveCairn.StartAsync(database.ConnectionString, path);
            await live.BootstrapAsync();
            await Enable(path, Path.Combine(root.FullName, "media"), passphrase);
            var cli = await PairDevice("cli", "cairn-cli");
            var desktop = await PairDevice("desktop", "cairn-desktop");
            var mcp = await live.MintMcpTokenAsync();

            await AssertCliDenied(cli, "vault_cli_grant_required");
            await AssertCliDenied(desktop, "forbidden");
            await AssertCliDenied(mcp, "");
            var device = await CliDevice();
            await GrantCli(passphrase, device);
            var granted = (await Call(Get, "cli-grants")).EnumerateArray().Single().GetProperty("grant");
            Assert.NotEqual(JsonValueKind.Null, granted.ValueKind);

            Assert.Equal("enabled", (await CliOk(cli, Get, "status")).GetProperty("state").GetString());
            await AssertCliDenied(desktop, "forbidden");
            var (proxied, proxyBody) = await Cli(cli, Get, "status", tweak: r => r.Headers.Add("X-Forwarded-For", "203.0.113.9"));
            Assert.Equal(Forbidden, proxied);
            Assert.Equal("https_required", proxyBody.GetProperty("code").GetString());
            var (cookie, _) = await Cli(cli, Get, "status", tweak: r => r.Headers.Add("Cookie", "cairn_session=x"));
            Assert.Equal(Forbidden, cookie);
            using (var web = live.Request(Get, "/v1/vault/cli/status"))
            {
                web.Headers.Add("Sec-Fetch-Site", "same-origin");
                using var response = await live.Client.SendAsync(web, Ct);
                Assert.Equal(Forbidden, response.StatusCode);
            }

            var created = await CliOk(cli, Post, "items", new { type = "token", title = "API", folder = "prod", fields = new { token = first } });
            var id = created.GetProperty("itemId").GetGuid();
            await CliOk(cli, Patch, $"items/{id}", new { fields = new { token = second } }, revision: 1);
            var listed = await CliOk(cli, Post, "items/search", new { query = "API" });
            Assert.Equal(1, listed.GetProperty("total").GetInt32());
            var detail = await CliOk(cli, Get, $"items/{id}");
            var diff = await CliOk(cli, Get, $"items/{id}/versions/1/diff");
            Assert.Equal("changed", diff.GetProperty("fields").EnumerateArray()
                .Single(f => f.GetProperty("field").GetString() == "token").GetProperty("status").GetString());
            await CliOk(cli, Post, $"items/{id}/disable", revision: 2);
            await CliOk(cli, Post, $"items/{id}/enable", revision: 3);
            await CliOk(cli, Delete, $"items/{id}", revision: 4);
            await CliOk(cli, Post, $"items/{id}/restore", revision: 5);
            Assert.Equal(NotFound, (await Cli(cli, Post, $"items/{id}/field-actions",
                new { version = 2, field = "token", action = "reveal" })).Status);
            Assert.Equal(NotFound, (await Cli(cli, Post, $"items/{id}/purge", new { })).Status);
            Assert.Equal(NotFound, (await Cli(cli, Get, "audit")).Status);

            var imported = await CliOk(cli, Post, "import", new { entries = new object[]
            {
                new { type = "token", title = "API", folder = "prod", fields = new { token = second } },
                new { type = "token", title = "DB", folder = "prod", tags = new[] { "env" }, fields = new { token = first } },
                new { type = "token", title = "API", folder = "", fields = new { token = third } },
            } });
            Assert.Equal(["unchanged", "created", "created"], imported.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("status").GetString()));
            var updated = await CliOk(cli, Post, "import", new { entries = new[]
            {
                new { type = "token", title = "API", folder = "prod", fields = new { token = third } },
            } });
            Assert.Equal("updated", updated.GetProperty("results")[0].GetProperty("status").GetString());

            var compared = await CliOk(cli, Post, "compare", new { entries = new[]
            {
                new { type = "token", title = "API", folder = "prod", fields = new { token = third } },
                new { type = "token", title = "DB", folder = "prod", fields = new { token = second } },
                new { type = "token", title = "Missing", folder = "prod", fields = new { token = second } },
            } });
            Assert.Equal(["match", "drift", "missing"], compared.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("status").GetString()));
            for (var i = 0; i < 4; i++)
                await CliOk(cli, Post, "compare", new { entries = new[] { new { type = "token", title = "DB", folder = "prod", fields = new { token = RandomText() } } } });
            var cooled = await CliOk(cli, Post, "compare", new { entries = new[] { new { type = "token", title = "DB", folder = "prod", fields = new { token = first } } } });
            Assert.Equal("cooldown", cooled.GetProperty("results")[0].GetProperty("status").GetString());
            Assert.Equal(BadRequest, (await Cli(cli, Post, "import", new { entries = Array.Empty<object>() })).Status);

            foreach (var json in new[] { created, listed, detail, diff, imported, updated, compared, cooled })
                foreach (var value in new[] { first, second, third })
                    Assert.DoesNotContain(value, json.GetRawText());

            await using (var db = database.CreateContext())
            {
                var audit = await db.Set<VaultAudit>().Where(a => a.Actor == "cli").Select(a => a.Action).ToListAsync(Ct);
                Assert.Contains("create", audit);
                Assert.Contains("edit", audit);
                Assert.Contains("compare", audit);
                Assert.Contains("cli_grant", await db.Set<VaultAudit>().Where(a => a.Actor == "web").Select(a => a.Action).ToListAsync(Ct));
            }

            var grantId = (await Call(Get, "cli-grants")).EnumerateArray().Single().GetProperty("grant").GetProperty("id").GetGuid();
            await Call(Delete, $"cli-grants/{grantId}", expected: NoContent);
            await AssertCliDenied(cli, "vault_cli_grant_required");

            await GrantCli(passphrase, device);
            await CliOk(cli, Get, "status");
            var challenge = (await Call(Post, "challenges", new { action = "change_passphrase" })).GetProperty("challengeId").GetGuid();
            var next = RandomText();
            await Call(Post, "change-passphrase", new { challengeId = challenge, passphrase, newPassphrase = next }, NoContent);
            await AssertCliDenied(cli, "vault_cli_grant_required");
            passphrase = next;
            handle = (await Call(Post, "unlock", new { passphrase })).GetProperty("handle").GetString();

            await GrantCli(passphrase, device);
            await CliOk(cli, Get, "status");
            var stop = await ControlPlane.SendAsync(path, new ControlRequest("vault-stop"), Ct);
            Assert.True(stop.Ok, stop.Error);
            await AssertCliDenied(cli, "vault_cli_grant_required");

            handle = (await Call(Post, "unlock", new { passphrase })).GetProperty("handle").GetString();
            await GrantCli(passphrase, device);
            await CliOk(cli, Get, "status");
            await live.JsonAsync(Delete, $"/v1/auth/devices/{device}", NoContent);
            await AssertCliDenied(cli, "", Unauthorized);
            await using (var db = database.CreateContext())
                Assert.All(await db.Set<VaultCliGrant>().ToListAsync(Ct), g => Assert.NotNull(g.RevokedAt));
        }
        finally { root.Delete(true); }
    }
}
