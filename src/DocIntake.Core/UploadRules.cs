
using System.Text.RegularExpressions;

namespace DocIntake.Core;

public partial class UploadRules
{
    public const long MaxBytes = 10 * 1024 *1024;

    /// <summary>Returns an error text, or null when the upload is fine.</summary>
    public static string? Validate(string? clinicId, long length, string contentType, ReadOnlySpan<byte> firstBytes)
    {
        if (!IsClinicId(clinicId))
            return "clinicId must be 1-50 characters: a-z, 0-9 or '-'.";
        if (length == 0) return "The file is empty.";
        if (length > MaxBytes) return "The file is larger than 10 MB.";
        if (ExtensionFor(contentType) is null) return "Only PDF, JPEG and PNG are allowed.";
        if (!SignatureMatches(contentType!, firstBytes)) return "The file content does not match its type.";
        return null;
    }

    private static bool IsClinicId(string? value) => value is not null && ClinicIdPattern().IsMatch(value);

    public static string? ExtensionFor(string? contentType) => contentType switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => null
    };

    private static bool SignatureMatches(string contentType, ReadOnlySpan<byte> b) => contentType switch
    {
        "application/pdf" => b.StartsWith("%PDF"u8),
        "image/jpeg" => b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "image/png" => b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]),
        _ => false
    };

    [GeneratedRegex(@"\A[a-z0-9-]{1,50}\z")]
    private static partial Regex ClinicIdPattern();
}