using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Emenda.Host.Services.Extraction;

public sealed class StudentOriginalSettings
{
    private const string Section = "Emenda:SharedOriginals";

    /// <summary>The shortest accepted student identifier.</summary>
    private const int MinStudentIdLength = 1;

    /// <summary>The longest accepted student identifier.</summary>
    private const int MaxStudentIdLength = 36;

    /// <summary>The shortest accepted signing key identifier.</summary>
    private const int MinKeyIdLength = 1;

    /// <summary>The longest accepted signing key identifier.</summary>
    private const int MaxKeyIdLength = 128;

    /// <summary>The group and other permission bits a private key file must not grant.</summary>
    private const int GroupAndOtherPermissionBits = 63;

    /// <summary>The smallest accepted RSA key size in bits.</summary>
    private const int MinRsaKeySizeBits = 2048;

    /// <summary>The lifetime of a signed hold token in seconds.</summary>
    private const int HoldTokenLifetimeSeconds = 60;

    internal Uri? BaseUri { get; private init; }
    internal HashSet<string> Students { get; private init; } = new(StringComparer.Ordinal);
    private RSAParameters key;
    private string kid = "", issuer = "", audience = "", subject = "";

    internal static bool ValidStudent(string id) => id.Length is >= MinStudentIdLength and <= MaxStudentIdLength && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static StudentOriginalSettings Read(IConfiguration configuration)
    {
        var cfg = configuration.GetSection(Section);
        var students = cfg.GetSection("EnabledStudents").Get<string[]>() ?? [];
        // Existing holds still require the signing key and Student endpoint after enrollment stops.
        if (students.Length == 0 && cfg["StudentBaseUrl"] is null && cfg["EmendaKeyId"] is null && cfg["EmendaKeyPath"] is null)
            return new();
        if (students.Length > 0 && cfg["Enabled"] is { } old && !bool.TrueString.Equals(old, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Remove obsolete {Section}:Enabled. Clear EnabledStudents to stop enrollment.");
        if (students.Any(id => id is null || !ValidStudent(id))) throw Invalid("EnabledStudents");
        if (!Uri.TryCreate(cfg["StudentBaseUrl"], UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.AbsolutePath != "/" || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0) throw Invalid("StudentBaseUrl");
        var kid = cfg["EmendaKeyId"];
        if (kid is not {Length: >=MinKeyIdLength and <=MaxKeyIdLength} || kid.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))) throw Invalid("EmendaKeyId");
        string Claim(string name,string fallback) => (cfg[name] ?? fallback) is {Length: >0} value && !value.Any(char.IsWhiteSpace) ? value : throw Invalid(name);
        var result = new StudentOriginalSettings { BaseUri=url, Students=new(students,StringComparer.Ordinal), kid=kid,
            issuer=Claim("Issuer","urn:ruoyu:mistake"), audience=Claim("Audience","urn:ruoyu:student-integration"), subject=Claim("Subject","ruoyu.mistake") };
        try
        {
            var path = cfg["EmendaKeyPath"] ?? "";
            if (!Path.IsPathFullyQualified(path) || !OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(path) & GroupAndOtherPermissionBits) != 0) throw Invalid("EmendaKeyPath");
            using var rsa = RSA.Create();
            rsa.ImportFromPem(File.ReadAllText(path));
            if (rsa.KeySize < MinRsaKeySizeBits) throw Invalid("EmendaKeyPath");
            result.key = rsa.ExportParameters(true);
        }
        catch (Exception e) when (e is IOException or ArgumentException or CryptographicException or UnauthorizedAccessException) { throw Invalid("EmendaKeyPath"); }
        return result;
    }
    private static InvalidOperationException Invalid(string name) => new($"Invalid {Section}:{name}.");

    internal string Sign()
    {
        using var rsa = RSA.Create();
        rsa.ImportParameters(key);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var unsigned = Part(new { alg="RS256",typ="JWT",kid }) + "." + Part(new {iss=issuer,aud=audience,sub=subject,iat=now,nbf=now,exp=now+HoldTokenLifetimeSeconds,jti=Guid.NewGuid().ToString("N"),scope="originals.hold"});
        return unsigned + "." + Base64Url.EncodeToString(rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
