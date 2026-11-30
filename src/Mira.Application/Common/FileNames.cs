using System.Text;
using System.Text.RegularExpressions;
using Mira.Domain.Enums;

namespace Mira.Application.Common;

/// <summary>
/// Filename and path rules. Everything a client sends is treated as untrusted: names are reduced to a
/// single safe path segment so they can never escape the storage root (NFR-SEC-006).
/// </summary>
public static partial class FileNames
{
    private const int MaxNameLength = 180;

    // Windows-invalid characters, hard-coded so behaviour does not depend on the host OS.
    private static readonly char[] InvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Reduces a client-supplied filename to one safe segment, keeping the extension when possible.</summary>
    public static string SanitizeFileName(string? name, string fallback = "file")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        // Keep only the last path segment for either separator style.
        var lastSep = name.LastIndexOfAny(['/', '\\']);
        var segment = lastSep >= 0 ? name[(lastSep + 1)..] : name;
        var cleaned = SanitizeSegment(segment, fallback, int.MaxValue);

        if (cleaned.Length > MaxNameLength)
        {
            var ext = Path.GetExtension(cleaned);
            if (ext.Length > 16)
            {
                ext = string.Empty;
            }

            cleaned = cleaned[..(MaxNameLength - ext.Length)].TrimEnd(' ', '.') + ext;
        }

        return cleaned;
    }

    /// <summary>Makes a single directory or file segment safe on Windows file systems.</summary>
    public static string SanitizeSegment(string? value, string fallback = "_", int maxLength = 100)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Normalize(NormalizationForm.FormC))
        {
            sb.Append(char.IsControl(c) || Array.IndexOf(InvalidChars, c) >= 0 ? '_' : c);
        }

        var result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0 || result is "." or "..")
        {
            return fallback;
        }

        var stem = result.Split('.')[0];
        if (ReservedNames.Contains(stem))
        {
            result = "_" + result;
        }

        return result.Length > maxLength ? result[..maxLength].TrimEnd('.', ' ') : result;
    }

    /// <summary>
    /// Validates an owner-supplied relative directory (e.g. "Backups\MIRA"). Returns the normalized
    /// form with '\' separators, or throws for rooted paths, traversal and invalid characters.
    /// </summary>
    public static string NormalizeRelativeDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var parts = value.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part is "." or ".." || part.IndexOfAny(InvalidChars) >= 0 || part.Any(char.IsControl) ||
                ReservedNames.Contains(part.Split('.')[0]) || part.EndsWith('.'))
            {
                throw MiraException.Validation($"'{part}' is not a valid folder name.");
            }
        }

        return string.Join('\\', parts);
    }

    /// <summary>Builds the library sub-directory for a file from the configured template (FR-FIL-004).</summary>
    public static string ApplyFolderTemplate(string template, string deviceName, FileCategory category, DateTime date)
    {
        var expanded = template
            .Replace("{device}", SanitizeSegment(deviceName, "device"), StringComparison.Ordinal)
            .Replace("{category}", CategoryFolder(category), StringComparison.Ordinal)
            .Replace("{yyyy}", date.ToString("yyyy"), StringComparison.Ordinal)
            .Replace("{MM}", date.ToString("MM"), StringComparison.Ordinal)
            .Replace("{dd}", date.ToString("dd"), StringComparison.Ordinal);

        var segments = expanded.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => SanitizeSegment(s))
            .Where(s => s is not "." and not "..");
        return string.Join('/', segments);
    }

    public static string CategoryFolder(FileCategory category) => category switch
    {
        FileCategory.Photo => "Photos",
        FileCategory.Video => "Videos",
        FileCategory.Audio => "Audio",
        FileCategory.Document => "Documents",
        _ => "Other",
    };

    /// <summary>Returns "name (n).ext" for collision n &gt; 1 (FR-FIL-006: never overwrite on a name clash).</summary>
    public static string WithCollisionSuffix(string fileName, int n)
    {
        if (n <= 1)
        {
            return fileName;
        }

        var ext = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return $"{stem} ({n}){ext}";
    }

    public static string ResolveMimeType(string fileName, string? clientMimeType)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (KnownTypes.TryGetValue(ext, out var known))
        {
            return known;
        }

        return clientMimeType is not null && MimeRegex().IsMatch(clientMimeType)
            ? clientMimeType.ToLowerInvariant()
            : "application/octet-stream";
    }

    public static FileCategory CategoryFor(string mimeType)
    {
        if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return FileCategory.Photo;
        }

        if (mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            return FileCategory.Video;
        }

        if (mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            return FileCategory.Audio;
        }

        if (mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || DocumentTypes.Contains(mimeType))
        {
            return FileCategory.Document;
        }

        return FileCategory.Other;
    }

    private static readonly Dictionary<string, string> KnownTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".heic"] = "image/heic", [".heif"] = "image/heif", [".bmp"] = "image/bmp",
        [".tif"] = "image/tiff", [".tiff"] = "image/tiff", [".dng"] = "image/x-adobe-dng",
        [".mp4"] = "video/mp4", [".mov"] = "video/quicktime", [".m4v"] = "video/x-m4v", [".3gp"] = "video/3gpp",
        [".mkv"] = "video/x-matroska", [".webm"] = "video/webm", [".avi"] = "video/x-msvideo",
        [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".aac"] = "audio/aac", [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg", [".flac"] = "audio/flac", [".opus"] = "audio/opus",
        [".pdf"] = "application/pdf", [".txt"] = "text/plain", [".md"] = "text/markdown", [".csv"] = "text/csv",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".zip"] = "application/zip", [".json"] = "application/json",
    };

    private static readonly HashSet<string> DocumentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf", "application/msword", "application/vnd.ms-excel", "application/vnd.ms-powerpoint",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        "application/rtf", "application/vnd.oasis.opendocument.text",
    };

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9!#$&^_.+-]{0,126}/[a-zA-Z0-9][a-zA-Z0-9!#$&^_.+-]{0,126}$")]
    private static partial Regex MimeRegex();
}
