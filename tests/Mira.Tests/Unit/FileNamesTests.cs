using Mira.Application.Common;
using Mira.Domain.Enums;

namespace Mira.Tests.Unit;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("IMG_0001.jpg", "IMG_0001.jpg")]
    [InlineData(@"..\..\Windows\system32\drivers\etc\hosts", "hosts")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\temp\\a.txt", "a.txt")]
    [InlineData("a<b>c:d\"e|f?g*h.png", "a_b_c_d_e_f_g_h.png")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("nul", "_nul")]
    [InlineData("trailing. . .", "trailing")]
    [InlineData("..", "file")]
    [InlineData("   ", "file")]
    [InlineData("tab\there.jpg", "tab_here.jpg")]
    public void SanitizeFileName_produces_a_single_safe_segment(string input, string expected) =>
        Assert.Equal(expected, FileNames.SanitizeFileName(input));

    [Fact]
    public void SanitizeFileName_truncates_long_names_but_keeps_the_extension()
    {
        var result = FileNames.SanitizeFileName(new string('x', 400) + ".jpeg");
        Assert.True(result.Length <= 180);
        Assert.EndsWith(".jpeg", result);
    }

    [Theory]
    [InlineData("MIRA", "MIRA")]
    [InlineData("Backups/MIRA/", @"Backups\MIRA")]
    [InlineData("", "")]
    public void NormalizeRelativeDirectory_accepts_simple_paths(string input, string expected) =>
        Assert.Equal(expected, FileNames.NormalizeRelativeDirectory(input));

    [Theory]
    [InlineData(@"..\Windows")]
    [InlineData("a/../../b")]
    [InlineData("C:")]
    [InlineData("bad|name")]
    [InlineData("AUX")]
    public void NormalizeRelativeDirectory_rejects_traversal_and_invalid_names(string input) =>
        Assert.Throws<MiraException>(() => FileNames.NormalizeRelativeDirectory(input));

    [Fact]
    public void ApplyFolderTemplate_builds_device_category_date_path()
    {
        var path = FileNames.ApplyFolderTemplate("{device}/{category}/{yyyy}/{MM}", "Alex's Pixel/../x", FileCategory.Video, new DateTime(2026, 3, 9));
        Assert.Equal("Alex's Pixel_.._x/Videos/2026/03", path);
        Assert.DoesNotContain("/../", "/" + path + "/");
    }

    [Theory]
    [InlineData("photo.HEIC", null, "image/heic", FileCategory.Photo)]
    [InlineData("clip.mov", null, "video/quicktime", FileCategory.Video)]
    [InlineData("report.pdf", "application/x-whatever", "application/pdf", FileCategory.Document)]
    [InlineData("unknown.xyz", "application/x-custom", "application/x-custom", FileCategory.Other)]
    [InlineData("unknown.xyz", "not a mime", "application/octet-stream", FileCategory.Other)]
    public void Mime_type_and_category_are_resolved(string name, string? clientMime, string expectedMime, FileCategory expectedCategory)
    {
        var mime = FileNames.ResolveMimeType(name, clientMime);
        Assert.Equal(expectedMime, mime);
        Assert.Equal(expectedCategory, FileNames.CategoryFor(mime));
    }

    [Fact]
    public void Collision_suffix_is_inserted_before_the_extension()
    {
        Assert.Equal("a.jpg", FileNames.WithCollisionSuffix("a.jpg", 1));
        Assert.Equal("a (3).jpg", FileNames.WithCollisionSuffix("a.jpg", 3));
        Assert.Equal("noext (2)", FileNames.WithCollisionSuffix("noext", 2));
    }
}
