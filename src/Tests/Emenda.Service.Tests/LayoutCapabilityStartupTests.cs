namespace Emenda.Service.Tests;

public sealed class LayoutCapabilityStartupTests
{
    private const string LayoutSecret = "layout-test-secret-key-42";

    private static Dictionary<string, string?> BaseSettings() => new()
    {
        ["ConnectionStrings__Emenda"] =
            "Host=127.0.0.1;Port=1;Database=unavailable;Username=none;Password=db-secret-marker",
        ["Mistake__Layout__BaseUrl"] = "http://127.0.0.1:9",
        ["Mistake__Layout__ApiKey"] = LayoutSecret,
        ["Emenda__Extraction__TutorBaseUrl"] = "http://127.0.0.1:8787",
        ["Emenda__Extraction__TutorApiKey"] = new string('t', 32)
    };

    [Fact]
    public async Task PreflightCannotBeCombinedWithAWriteCommand()
    {
        var result = await HostProcess.RunHostAsync(["--check-config", "--upgrade-known-db"], BaseSettings());
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Usage: dotnet Emenda.Host.dll --check-config", result.Output);
        Assert.DoesNotContain("DatabaseConnectionSource", result.Output);
    }

    [Fact]
    public async Task NoUpstreamsAllowsStandalonePreflightWithoutDatabaseOrLayout()
    {
        var settings = BaseSettings();
        foreach (var key in settings.Keys.Where(k => !k.StartsWith("ConnectionStrings"))) settings[key] = null;
        var result = await HostProcess.RunHostAsync(["--check-config"], settings);
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("Layout detection: Enabled=False", result.Output);
        Assert.DoesNotContain("Layout HTTP budget", result.Output);
    }

    [Theory]
    [InlineData("Emenda__Security__DynamicCallers__Path", "missing-callers.json")]
    [InlineData("Emenda__Admin__StudentDirectory__ApiKey", "invalid")]
    [InlineData("Emenda__Security__PortalStudentAssertions__0__PublicKeyPem", "invalid")]
    [InlineData("Oss__LegacyImageBucket", "emenda-host-tests")]
    public async Task InvalidLocalInputsBlockReplacement(string key, string value)
    {
        var settings = BaseSettings();
        settings[key] = value;
        var result = await HostProcess.RunHostAsync(["--check-config"], settings);
        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("Emenda configuration valid.", result.Output);
        Assert.DoesNotContain(LayoutSecret, result.Output);
    }

    [Theory]
    [InlineData("Emenda__Extraction__TutorBaseUrl", null)]
    [InlineData("Emenda__Extraction__TutorApiKey", "too-short")]
    [InlineData("Mistake__Layout__Enabled", "false")]
    [InlineData("Emenda__Extraction__Enabled", "false")]
    public async Task IncompleteOrConflictingSettingsFailPreflight(string key, string? value)
    {
        var settings = BaseSettings();
        settings[key] = value;
        var result = await HostProcess.RunHostAsync(["--check-config"], settings);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(key.Replace("__", ":").Split(':').Last(), result.Output);
        Assert.DoesNotContain(LayoutSecret, result.Output);
        Assert.DoesNotContain("Database: PostgreSQL", result.Output);
    }

    [Theory]
    [InlineData(null, "Mistake:Layout:BaseUrl is required for extraction.")]
    [InlineData(" ", "Mistake:Layout:BaseUrl is required for extraction.")]
    [InlineData("not a url", "Mistake:Layout:BaseUrl must be an absolute HTTP(S) base URL without credentials, path, query or fragment.")]
    [InlineData("http://127.0.0.1:9/path", "Mistake:Layout:BaseUrl must be an absolute HTTP(S) base URL without credentials, path, query or fragment.")]
    [InlineData("http://user:pass@127.0.0.1:9", "Mistake:Layout:BaseUrl must be an absolute HTTP(S) base URL without credentials, path, query or fragment.")]
    [InlineData("ftp://127.0.0.1:9", "Mistake:Layout:BaseUrl must be an absolute HTTP(S) base URL without credentials, path, query or fragment.")]
    public async Task EnabledRequiresAValidAdministratorBaseUrlAsync(string? baseUrl, string diagnostic)
    {
        var settings = BaseSettings();
        settings["Mistake__Layout__BaseUrl"] = baseUrl;
        settings["Mistake__Layout__ApiKey"] = LayoutSecret;
        var result = await HostProcess.RunHostAsync([], settings);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(diagnostic, result.Output);
        Assert.DoesNotContain("Database: PostgreSQL", result.Output);
    }

    [Fact]
    public async Task EnabledRequiresTheScopedCredentialAsync()
    {
        var settings = BaseSettings();
        settings["Mistake__Layout__BaseUrl"] = "http://127.0.0.1:9";
        settings["Mistake__Layout__ApiKey"] = null;
        var result = await HostProcess.RunHostAsync([], settings);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Mistake:Layout:ApiKey is required for extraction.", result.Output);
        Assert.DoesNotContain("Database: PostgreSQL", result.Output);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    public async Task EnabledRejectsOutOfBoundBudgetsAsync(int budgetSeconds)
    {
        var settings = BaseSettings();
        settings["Mistake__Layout__BaseUrl"] = "http://127.0.0.1:9";
        settings["Mistake__Layout__ApiKey"] = LayoutSecret;
        settings["Mistake__Layout__PerImageBudgetSeconds"] = budgetSeconds.ToString();
        var result = await HostProcess.RunHostAsync([], settings);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Mistake:Layout:PerImageBudgetSeconds must be an integer from 1 to 3600.", result.Output);
    }

    [Fact]
    public async Task EnabledStartupLogsMaskedCredentialBudgetAndInfiniteTimeoutWithoutRequests()
    {
        // The StructaDoc base URL points at a request-counting probe: a correct startup
        // wires the client without sending anything to it.
        await using var structaDoc = await HostProcess.RequestProbe.StartAsync();
        var settings = BaseSettings();
        settings["Mistake__Layout__BaseUrl"] = $"http://127.0.0.1:{structaDoc.Port}";
        settings["Mistake__Layout__ApiKey"] = LayoutSecret;
        var result = await HostProcess.RunHostAsync(["--check-config"], settings);
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("Layout detection: Enabled=True", result.Output);
        // Credential masked through SensitiveDataMasker, never printed in clear.
        Assert.Contains("ApiKey=layo****y-42", result.Output);
        Assert.DoesNotContain(LayoutSecret, result.Output);
        // Parent criterion 3 evidence: the wired budget and the infinite HttpClient timeout
        // that leaves the 120-second cloud deadline to the per-image budget.
        Assert.Contains("Layout HTTP budget: PerImageBudgetSeconds=180, MaxConcurrentExchanges=4", result.Output);
        Assert.Contains("HttpClientTimeout=Infinite", result.Output);
        // Zero requests at startup, enabled or not.
        Assert.Equal(0, structaDoc.RequestCount);
    }
}
