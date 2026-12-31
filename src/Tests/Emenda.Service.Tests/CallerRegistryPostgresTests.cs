using Emenda.Host.Security;
using Npgsql;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Emenda.Service.Tests;

public sealed class CallerRegistryPostgresTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"emenda-callers-{Guid.NewGuid():N}");
    private string StorePath => Path.Combine(_root, "emenda-callers.json");

    private DynamicCallerStore CreateStore() => new(StorePath, NullLogger<DynamicCallerStore>.Instance);

    private async Task BootstrapAsync(string json = "{\"version\":1,\"callers\":[]}")
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(StorePath, json);
    }

    [Fact]
    public async Task PostgresRecoveryKeepsRevocationsScopesAndMcpBindingsWithoutLegacyFiles()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var ct = CancellationToken.None;
        string[] names = ["platform", "retired", "disabled", "static-only"];
        Task InitializeAsync(DynamicCallerStore? store, bool checkOnly = false) =>
            DynamicCallerStore.InitializeAsync(store, database.Connection, names, checkOnly);
        await BootstrapAsync("""{"version":2,"callers":[{"name":"invalid","deleted":true}]}""");
        await Assert.ThrowsAsync<DynamicCallerStoreUnavailableException>(() => InitializeAsync(CreateStore()));
        await BootstrapAsync();
        var legacy = CreateStore();
        await legacy.UpsertAsync("platform", "old-dynamic", "admin", "retain");
        await legacy.UpdateAsync("platform", null, null, true);
        await legacy.UpsertAsync("disabled", "disabled-key", "admin", "");
        await legacy.UpdateAsync("disabled", false, null, true);
        await legacy.UpsertAsync("retired", "retired-key", "admin", "");
        await legacy.RemoveAsync("retired");
        var (key, token) = await legacy.IssueMcpKeyAsync("platform", "student", "agent", "admin", ct);
        var first = CreateStore();
        await InitializeAsync(first, true);
        await InitializeAsync(first);
        await using (var db = new NpgsqlConnection(database.Connection))
        {
            await db.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT document::text FROM emenda_security.registry", db);
            var text = Assert.IsType<string>(await cmd.ExecuteScalarAsync());
            Assert.DoesNotContain("old-dynamic", text);
            Assert.DoesNotContain("disabled-key", text);
            Assert.DoesNotContain(token, text);
        }
        var old = Registry(first, ("platform", "original-static"));
        Assert.Equal(new CallerAuthenticationMatch("platform", true), await old.MatchAsync("old-dynamic"));
        Assert.Null(await old.MatchAsync("original-static"));
        Assert.Equal(key, Assert.Single(await first.ListMcpKeysAsync(ct)));
        File.Delete(StorePath);
        await InitializeAsync(CreateStore(), true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => InitializeAsync(null));
        var restored = CreateStore();
        await InitializeAsync(restored);
        var registry = Registry(restored, ("platform", "replacement-static"), ("retired", "new-retired"), ("RETIRED", "second-retired"),
            ("disabled", "new-disabled"), ("Disabled", "second-disabled"), ("static-only", "new-static"));
        Assert.Null(await registry.MatchAsync("replacement-static"));
        Assert.Null(await registry.MatchAsync("new-retired"));
        Assert.Null(await registry.MatchAsync("new-disabled"));
        Assert.Equal(new CallerAuthenticationMatch("static-only", false), await registry.MatchAsync("new-static"));
        Assert.Null(await registry.MatchAsync("second-retired"));
        Assert.Null(await registry.MatchAsync("second-disabled"));
        var before = (await registry.ListAsync(ct)).Single(c => c.Name == "platform");
        Assert.NotNull(await restored.RotateAsync(before, "replacement", "admin", ct));
        Assert.Null(await first.RotateAsync(before, "outdated", "admin", ct));
        await restored.UpsertAsync("disabled", "replacement-disabled", "admin", "");
        Assert.Null(await old.MatchAsync("old-dynamic"));
        Assert.Null(await registry.MatchAsync("replacement-disabled"));
        Assert.Equal(new CallerAuthenticationMatch("platform", true), await registry.MatchAsync("replacement"));
        var rotated = await restored.RotateMcpKeyAsync(key.Id, "admin", ct);
        Assert.NotNull(rotated);
        var current = Assert.Single(await first.ListMcpKeysAsync(ct));
        Assert.Equal(key with { Digest = Convert.ToHexStringLower(DynamicCallerStore.Digest(rotated)) }, current);
        Assert.NotEqual(key.Digest, current.Digest);
        var stale = (await old.ListAsync(ct)).Single(c => c.Name == "platform");
        await restored.RemoveAsync("platform");
        Assert.Null(await first.RotateAsync(stale, "late-rotation", "admin", ct));
        Assert.Null(await registry.MatchAsync("late-rotation"));
        await BootstrapAsync("not json");
        var restart = CreateStore();
        await InitializeAsync(restart);
        Assert.Empty(await restart.ListMcpKeysAsync(ct));
        Assert.Null(await restart.RotateMcpKeyAsync(key.Id, "admin", ct));
        Assert.Null(await old.MatchAsync("replacement"));
        Assert.Null(await old.MatchAsync("original-static"));
        await using var context = database.CreateContext();
        await Emenda.Database.DatabaseInitializer.InitializeAsync(context, NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task PostgresImportsVersionOneWithoutRevivingStaticPredecessor()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await BootstrapAsync("""{"version":1,"callers":[{"name":"platform","apiKey":"dynamic","enabled":false}]}""");
        var first = CreateStore();
        await DynamicCallerStore.InitializeAsync(first, database.Connection, ["platform"], false);
        var registry = Registry(first, ("platform", "configured"));
        Assert.Null(await registry.MatchAsync("configured"));
        Assert.Null(await registry.MatchAsync("dynamic"));
        await first.UpdateAsync("platform", true, null);
        Assert.Equal(new CallerAuthenticationMatch("platform", false), await registry.MatchAsync("dynamic"));
    }

    [Fact]
    public async Task RotationPreservesStaticRestrictionsAndDoesNotReviveDisabledCallers()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await BootstrapAsync("""{"version":1,"callers":[]}""");
        var store = CreateStore();
        await DynamicCallerStore.InitializeAsync(store, database.Connection, ["original"], false);
        var options = new ProductCallerAuthenticationOptions();
        options.Callers.Add(new ProductCallerCredential
        {
            Name = "original", ApiKey = "old", Enabled = false, Scopes = ["product.access"],
            ExpiresAt = DateTimeOffset.UnixEpoch
        });
        var registry = new CallerRegistry(new OptionsMonitorStub(options), store);
        var before = Assert.Single(await registry.ListAsync());
        Assert.False(before.IsActiveProduct);
        Assert.NotNull(await store.RotateAsync(before, "replacement", "operator", default));
        var after = Assert.Single(await registry.ListAsync());
        Assert.False(after.Enabled);
        Assert.Equal(before.Scopes, after.Scopes);
        Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        Assert.Null(await registry.MatchAsync("old"));
        Assert.Null(await registry.MatchAsync("replacement"));
        await store.UpdateAsync("original", true, null);
        Assert.Null(await registry.MatchAsync("replacement"));
    }

    private static CallerRegistry Registry(DynamicCallerStore? store, params (string Name, string Key)[] callers)
    {
        var options = new ProductCallerAuthenticationOptions();
        options.Callers.AddRange(callers.Select(c => new ProductCallerCredential { Name = c.Name, ApiKey = c.Key }));
        return new CallerRegistry(new OptionsMonitorStub(options), store);
    }

    private sealed class OptionsMonitorStub(ProductCallerAuthenticationOptions current)
        : IOptionsMonitor<ProductCallerAuthenticationOptions>
    {
        public ProductCallerAuthenticationOptions CurrentValue => current;
        public ProductCallerAuthenticationOptions Get(string? name) => current;
        public IDisposable? OnChange(Action<ProductCallerAuthenticationOptions, string?> listener) => null;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
