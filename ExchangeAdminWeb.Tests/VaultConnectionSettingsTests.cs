using System.Text.Json;
using System.Xml.Linq;
using ExchangeAdminWeb.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The vault connection the build ships with in vault-connection.json: read at the first read and never when built, its
/// connection or content refusal kept and a missing or unreadable file looked for again;
/// the rules each value is held to; the exact sentence each refusal gives; and that the file is the one place the values
/// are written and is published with the application.
/// </summary>
public sealed class VaultConnectionSettingsTests : IDisposable
{
    private const string Token = "https://platform.example.test/identity/api/oauth2/token/xpmplatform";
    private const string Vault = "https://vault.example.test/SecretServer";
    private const string Name = "Example_Platform_Client";

    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private string FilePath => Path.Combine(_temp.Path, VaultConnectionSettings.FileName);

    private void WriteFile(string text) => File.WriteAllText(FilePath, text);

    private static string Json(string? token, string? vault, string? name)
    {
        var values = new Dictionary<string, string>();
        if (token is not null)
            values[VaultConnectionSettings.TokenUrlKey] = token;
        if (vault is not null)
            values[VaultConnectionSettings.VaultUrlKey] = vault;
        if (name is not null)
            values[VaultConnectionSettings.CredentialTargetKey] = name;
        return JsonSerializer.Serialize(values);
    }

    private VaultConnectionSettings Settings() => new(() => FilePath);

    [Fact]
    public void ThreeValidValues_AreTheConnection()
    {
        WriteFile(Json(Token, Vault, Name));

        var read = Settings().Read();

        Assert.Null(read.Refusal);
        Assert.Equal(new VaultConnection(Token, Vault, Name), read.Connection);
    }

    [Fact]
    public void SurroundingSpaces_AreTrimmed()
    {
        WriteFile(Json("  " + Token + " ", "\t" + Vault + "  ", "  " + Name + "  "));

        Assert.Equal(new VaultConnection(Token, Vault, Name), Settings().Read().Connection);
    }

    private const string TokenInvalid =
        "vault-connection.json: TokenUrl must be an absolute https address with no user name, password, query or fragment in it, so no secret is read.";

    private const string VaultInvalid =
        "vault-connection.json: VaultUrl must be an absolute https address with no user name, password, query or fragment in it, so no secret is read.";

    private const string TokenNotSet = "vault-connection.json: TokenUrl is not set, so no secret is read.";
    private const string VaultNotSet = "vault-connection.json: VaultUrl is not set, so no secret is read.";
    private const string NameNotSet = "vault-connection.json: CredentialTarget is not set, so no secret is read.";
    private const string NotJson = "The vault connection file vault-connection.json is not a JSON object, so no secret is read.";

    public static TheoryData<string, string> Refusals => new()
    {
        // each missing
        { Json(null, Vault, Name), TokenNotSet },
        { Json("  ", Vault, Name), TokenNotSet },
        { Json(Token, null, Name), VaultNotSet },
        { Json(Token, "", Name), VaultNotSet },
        { Json(Token, Vault, null), NameNotSet },
        { Json(Token, Vault, "   "), NameNotSet },
        { "{\"TokenUrl\":null,\"VaultUrl\":\"" + Vault + "\",\"CredentialTarget\":\"" + Name + "\"}", TokenNotSet },
        { "{\"TokenUrl\":\"" + Token + "\",\"VaultUrl\":\"" + Vault + "\",\"CredentialTarget\":7}", NameNotSet },
        { "{}", TokenNotSet },

        // not text, http, relative, or not an address
        { "{\"TokenUrl\":42,\"VaultUrl\":\"" + Vault + "\",\"CredentialTarget\":\"" + Name + "\"}", TokenInvalid },
        { Json("http://platform.example.test/token", Vault, Name), TokenInvalid },
        { Json(Token, "http://vault.example.test", Name), VaultInvalid },
        { Json("platform.example.test/token", Vault, Name), TokenInvalid },
        { Json("/identity/api/oauth2/token", Vault, Name), TokenInvalid },
        { Json(Token, "vault.example.test", Name), VaultInvalid },
        { Json(Token, "https:vault.example.test", Name), VaultInvalid },
        { Json("ftp://platform.example.test/token", Vault, Name), TokenInvalid },

        // a user name or password in either address
        { Json("https://someone@platform.example.test/token", Vault, Name), TokenInvalid },
        { Json("https://someone:pass@platform.example.test/token", Vault, Name), TokenInvalid },
        { Json(Token, "https://someone@vault.example.test", Name), VaultInvalid },
        { Json(Token, "https://:pass@vault.example.test", Name), VaultInvalid },

        // a query or fragment on either address
        { Json(Token, "https://vault.example.test/SecretServer?x=1", Name), VaultInvalid },
        { Json(Token, "https://vault.example.test/SecretServer?", Name), VaultInvalid },
        { Json(Token, "https://vault.example.test/SecretServer#part", Name), VaultInvalid },
        { Json("https://platform.example.test/token?scope=all", Vault, Name), TokenInvalid },
        { Json("https://platform.example.test/token#x", Vault, Name), TokenInvalid },

        // not a JSON object
        { "not json", NotJson },
        { "", NotJson },
        { "[\"" + Token + "\"]", NotJson },
        { "\"" + Token + "\"", NotJson },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void AValueMissingOrInvalid_OrAFileThatIsNotAnObject_IsRefused_WithItsExactSentence(string text, string sentence)
    {
        WriteFile(text);

        var read = Settings().Read();

        Assert.Null(read.Connection);
        Assert.Equal(sentence, read.Refusal);
    }

    [Fact]
    public void AMissingFile_IsRefused_NamingTheFile()
    {
        var read = Settings().Read();

        Assert.Null(read.Connection);
        Assert.Equal("The vault connection file vault-connection.json is not in the application's folder, so no secret is read.", read.Refusal);
    }

    [Fact]
    public void AFileThatCannotBeRead_IsRefused_NamingTheFile()
    {
        WriteFile(Json(Token, Vault, Name));
        using var held = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var read = Settings().Read();

        Assert.Null(read.Connection);
        Assert.Equal("The vault connection file vault-connection.json could not be read, so no secret is read.", read.Refusal);
    }

    private (VaultConnectionSettings Settings, Func<int> Asked) Counted()
    {
        var asked = 0;
        var settings = new VaultConnectionSettings(() =>
        {
            Interlocked.Increment(ref asked);
            return FilePath;
        });
        return (settings, () => Volatile.Read(ref asked));
    }

    [Fact]
    public void TheFile_IsReadAtTheFirstRead_NotWhenBuilt_AndAConnectionIsKept()
    {
        var (settings, asked) = Counted();
        WriteFile(Json(Token, Vault, Name)); // written after the object was built
        Assert.Equal(0, asked());

        Assert.Equal(new VaultConnection(Token, Vault, Name), settings.Read().Connection);
        File.Delete(FilePath);
        Assert.Equal(new VaultConnection(Token, Vault, Name), settings.Read().Connection);
        Assert.Equal(1, asked());
    }

    // A refusal of what the file holds is kept for the life of the process, as a connection is.
    [Fact]
    public void ARefusalOfTheFilesContent_IsKept_EvenWhenTheFileIsMendedAfterwards()
    {
        var (settings, asked) = Counted();
        WriteFile(Json("http://platform.example.test/token", Vault, Name));

        Assert.Equal(TokenInvalid, settings.Read().Refusal);
        WriteFile(Json(Token, Vault, Name));
        Assert.Equal(TokenInvalid, settings.Read().Refusal);
        Assert.Equal(TokenInvalid, settings.Peek()?.Refusal);
        Assert.Equal(1, asked());
    }

    // A file that is not there yet at the first secret read is looked for again at the next: once it is in place, the
    // connection is read from it and kept.
    [Fact]
    public void AMissingFile_IsNotKept_TheNextReadLooksAgain()
    {
        var (settings, asked) = Counted();

        Assert.Equal(VaultConnectionSettings.FileMissing, settings.Read().Refusal);
        WriteFile(Json(Token, Vault, Name));
        Assert.Equal(VaultConnectionSettings.FileMissing, settings.Peek()?.Refusal); // Peek reads nothing
        Assert.Equal(1, asked());

        Assert.Equal(new VaultConnection(Token, Vault, Name), settings.Read().Connection);
        Assert.Equal(new VaultConnection(Token, Vault, Name), settings.Peek()?.Connection);
        File.Delete(FilePath);
        Assert.Equal(new VaultConnection(Token, Vault, Name), settings.Read().Connection);
        Assert.Equal(2, asked());
    }

    [Fact]
    public void AFileThatCouldNotBeRead_IsNotKept_TheNextReadLooksAgain()
    {
        var (settings, _) = Counted();
        WriteFile(Json(Token, Vault, Name));

        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(VaultConnectionSettings.FileUnreadable, settings.Read().Refusal);

        Assert.Equal(new VaultConnection(Token, Vault, Name), settings.Read().Connection);
    }

    // Whatever the file holds, a read never throws: text that cannot be decoded is a value that is not text.
    [Theory]
    [InlineData("{\"TokenUrl\":\"\\ud800\",\"VaultUrl\":\"" + Vault + "\",\"CredentialTarget\":\"" + Name + "\"}", TokenInvalid)]
    [InlineData("{\"TokenUrl\":\"" + Token + "\",\"VaultUrl\":\"https://vault.example.test/\\udc00\",\"CredentialTarget\":\"" + Name + "\"}", VaultInvalid)]
    [InlineData("{\"TokenUrl\":\"" + Token + "\",\"VaultUrl\":\"" + Vault + "\",\"CredentialTarget\":\"\\ud800\"}", NameNotSet)]
    public void TextThatCannotBeDecoded_IsARefusalOfTheContent_NeverAThrow(string text, string sentence)
    {
        var (settings, asked) = Counted();
        WriteFile(text);

        var read = settings.Read();
        Assert.Equal(sentence, read.Refusal);

        Assert.Same(read, settings.Read());
        Assert.Same(read, settings.Peek());
        Assert.Equal(1, asked());
    }

    // Reads that arrive while the first is reading the file wait for it and take its answer: the file is read once.
    [Fact]
    public async Task ConcurrentFirstReads_ReadTheFileOnce()
    {
        WriteFile(Json(Token, Vault, Name));
        var asked = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var settings = new VaultConnectionSettings(() =>
        {
            if (Interlocked.Increment(ref asked) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }

            return FilePath;
        });

        var first = Task.Run(settings.Read, TestContext.Current.CancellationToken);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var others = Enumerable.Range(0, 4).Select(_ => Task.Run(settings.Read, TestContext.Current.CancellationToken)).ToArray();

        // Give the others time to reach the file if anything let them past the first read.
        SpinWait.SpinUntil(() => Volatile.Read(ref asked) > 1, TimeSpan.FromMilliseconds(300));
        release.Set();
        var reads = await Task.WhenAll(others.Prepend(first));

        Assert.Equal(1, Volatile.Read(ref asked));
        Assert.All(reads, read => Assert.Same(reads[0], read));
    }

    // What the vault status is drawn from: it gives the outcome a secret read already made and never makes the read.
    [Fact]
    public void Peek_IsNotReadYet_UntilASecretReadReadsTheFile_AndNeverReadsItItself()
    {
        var asked = 0;
        var settings = new VaultConnectionSettings(() =>
        {
            asked++;
            return FilePath;
        });
        WriteFile(Json(Token, Vault, Name));

        Assert.Null(settings.Peek());
        Assert.Null(settings.Peek());
        Assert.Equal(0, asked);

        var read = settings.Read();
        Assert.Same(read, settings.Peek());
        Assert.Equal(1, asked);
    }

    [Fact]
    public void Peek_AfterARefusedRead_GivesTheRefusal()
    {
        var settings = Settings();
        Assert.Null(settings.Peek());

        settings.Read();

        Assert.Equal(VaultConnectionSettings.FileMissing, settings.Peek()?.Refusal);
    }

    [Fact]
    public void ThePublicConstructor_ReadsNothing_AndAContentRootThatThrows_IsARefusal_NotAThrow()
    {
        var environment = Substitute.For<IWebHostEnvironment>();
        environment.ContentRootPath.Returns(_ => throw new InvalidOperationException("no content root"));

        var settings = new VaultConnectionSettings(environment);
        Assert.Empty(environment.ReceivedCalls());

        Assert.Equal(VaultConnectionSettings.FileUnreadable, settings.Read().Refusal);
    }

    [Fact]
    public void ThePublicConstructor_ReadsTheFileFromTheContentRoot()
    {
        WriteFile(Json(Token, Vault, Name));
        var environment = Substitute.For<IWebHostEnvironment>();
        environment.ContentRootPath.Returns(_temp.Path);

        Assert.Equal(new VaultConnection(Token, Vault, Name), new VaultConnectionSettings(environment).Read().Connection);
    }

    [Fact]
    public void TheSettingsType_TakesNoConfiguration()
    {
        foreach (var constructor in typeof(VaultConnectionSettings).GetConstructors(
                     System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
        {
            Assert.DoesNotContain(constructor.GetParameters(), p => typeof(IConfiguration).IsAssignableFrom(p.ParameterType));
        }
    }

    // ---- the file the build ships with ---------------------------------------------------------------------

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ExchangeAdminWeb.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root from the test base directory.");
    }

    private static string ShippedFile => Path.Combine(RepoRoot(), VaultConnectionSettings.FileName);

    // The rules, never the values: the values are this deployment's, and no test names them.
    [Fact]
    public void TheShippedFile_HoldsAConnectionThatPassesTheRules()
    {
        var read = new VaultConnectionSettings(() => ShippedFile).Read();

        Assert.Null(read.Refusal);
        Assert.NotNull(read.Connection);
    }

    [Fact]
    public void TheShippedFile_IsPublished_AndCopiedToTheBuildOutput()
    {
        var project = XDocument.Load(Path.Combine(RepoRoot(), "ExchangeAdminWeb.csproj"));
        var content = project.Descendants("Content")
            .Where(c => (string?)c.Attribute("Include") == VaultConnectionSettings.FileName)
            .ToList();

        var item = Assert.Single(content);
        Assert.Equal("Always", (string?)item.Attribute("CopyToPublishDirectory"));
        Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToOutputDirectory"));

        // The build output this test runs from carries it, through the project reference.
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, VaultConnectionSettings.FileName)),
            "vault-connection.json is not in the build output");
    }

    private static readonly string[] TextExtensions =
    [
        ".cs", ".razor", ".cshtml", ".ps1", ".psm1", ".psd1", ".md", ".json", ".sample", ".yml", ".yaml", ".xml", ".csproj",
        ".slnx", ".props", ".targets", ".js", ".css", ".html", ".txt", ".config", ".cmd", ".bat", ".sh",
    ];

    private static readonly string[] SkippedFolders = [".git", "bin", "obj", ".vs", "TestResults", "_not_for_github", "node_modules"];

    // The one file besides the shipped one that may hold the stored credential's name, and on how many lines at most: the
    // set-up scripts' test passes the same name to the scripts as a parameter value, on two lines. Fewer is fine.
    private static readonly string FixtureNamingTheCredential = Path.Combine("tests", "ps", "DeployInvariants.Tests.ps1");
    private const int FixtureLinesNamingTheCredentialAtMost = 2;

    // What is wrong with the fixture naming the stored credential's name on this many lines; null when nothing is.
    private static string? FixtureOffence(string relative, int lines) =>
        lines > FixtureLinesNamingTheCredentialAtMost
            ? $"{relative}: the stored credential's name on {lines} lines, more than {FixtureLinesNamingTheCredentialAtMost}"
            : null;

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void TheFixture_MayNameTheStoredCredentialOnAtMostTwoLines(int lines, bool offends)
    {
        Assert.Equal(offends, FixtureOffence(FixtureNamingTheCredential, lines) is not null);
    }

    // Neither address and not the stored credential's name in any tracked file but the shipped one (outside .agents and
    // docs/history), the one counted fixture excepted. This test takes the values from the file and holds none of them.
    [Fact]
    public void TheShippedValues_AreWrittenInNoOtherFile()
    {
        var root = RepoRoot();
        var connection = new VaultConnectionSettings(() => ShippedFile).Read().Connection
            ?? throw new InvalidOperationException("the shipped file holds no connection");
        var addresses = new[]
        {
            new Uri(connection.TokenUrl).Host,
            new Uri(connection.VaultUrl).Host,
        };

        var offenders = new List<string>();
        foreach (var file in Files(root))
        {
            var relative = Path.GetRelativePath(root, file);
            if (relative == VaultConnectionSettings.FileName)
                continue;

            var text = File.ReadAllText(file);
            foreach (var address in addresses)
            {
                if (text.Contains(address, StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{relative}: {address}");
            }

            if (relative.Equals(FixtureNamingTheCredential, StringComparison.OrdinalIgnoreCase))
            {
                var lines = File.ReadAllLines(file).Count(line => line.Contains(connection.CredentialTarget, StringComparison.OrdinalIgnoreCase));
                if (FixtureOffence(relative, lines) is { } offence)
                    offenders.Add(offence);
            }
            else if (text.Contains(connection.CredentialTarget, StringComparison.OrdinalIgnoreCase))
            {
                offenders.Add($"{relative}: the stored credential's name");
            }
        }

        Assert.Empty(offenders);
    }

    // The files git tracks, so an ignored or untracked local file decides nothing. No list is a failure, never a pass.
    private static IEnumerable<string> Files(string root)
    {
        foreach (var relative in TrackedFiles(root))
        {
            var folders = relative.Split('/')[..^1];
            if (folders.Any(folder => SkippedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                || relative.StartsWith(".agents/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("docs/history/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var file = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (TextExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && File.Exists(file))
                yield return file;
        }
    }

    private static List<string> TrackedFiles(string root)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var argument in new[] { "-c", "core.quotepath=off", "ls-files", "-z", "--", "." })
            start.ArgumentList.Add(argument);

        using var git = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException("git could not be started, so the tracked files could not be listed");
        var errors = git.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();

        var files = output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (git.ExitCode != 0 || files.Count == 0)
            throw new InvalidOperationException($"git ls-files listed no tracked files (exit {git.ExitCode}): {errors.Result}");

        return files;
    }
}
