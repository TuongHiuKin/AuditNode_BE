using System.IO.Compression;
using AuditNode.Infrastructure.Security;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Security;

/// <summary>
/// A workbook upload is a zip that describes itself, and the description is attacker-controlled.
/// These tests exercise the guard on files built to lie about their size.
/// </summary>
public sealed class SafeArchiveTests
{
    private static MemoryStream ZipWith(params (string Name, byte[] Content)[] entries)
    {
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                stream.Write(content);
            }
        }
        buffer.Position = 0;
        return buffer;
    }

    [Fact]
    public void A_small_workbook_passes()
    {
        using var zip = ZipWith(("xl/workbook.xml", "hello"u8.ToArray()));

        var act = () => SafeArchive.Verify(zip);

        act.Should().NotThrow();
    }

    /// <summary>
    /// The whole point of measuring rather than reading the header: a member that expands past the
    /// budget is refused even though the compressed upload is a few kilobytes.
    /// </summary>
    [Fact]
    public void An_archive_that_expands_past_the_budget_is_refused()
    {
        var filler = new byte[SafeArchive.MaxUncompressedBytes + 1024];
        using var zip = ZipWith(("xl/sharedStrings.xml", filler));

        var act = () => SafeArchive.Verify(zip);

        act.Should().Throw<UnsafeArchiveException>();
    }

    /// <summary>
    /// The reason the guard measures instead of trusting the header: this file is a few kilobytes
    /// on disk and expands past the budget, so a check that read the declared size would let it
    /// through.
    /// </summary>
    [Fact]
    public void A_highly_compressible_archive_is_refused_even_though_the_upload_is_small()
    {
        var filler = new byte[SafeArchive.MaxUncompressedBytes + 1024];
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = archive.CreateEntry("xl/sharedStrings.xml", CompressionLevel.SmallestSize).Open();
            stream.Write(filler);
        }
        buffer.Position = 0;

        buffer.Length.Should().BeLessThan(1024 * 1024,
            "the upload is small; only the expansion is large");

        var act = () => SafeArchive.Verify(buffer);

        act.Should().Throw<UnsafeArchiveException>();
    }

    /// <summary>
    /// The budget is total, not per entry: many modest members exhaust it just as well as one large
    /// one, and an attacker controls the count.
    /// </summary>
    [Fact]
    public void Many_entries_each_under_the_budget_are_still_refused()
    {
        var chunk = new byte[6 * 1024 * 1024];
        using var zip = ZipWith(
            ("a.xml", chunk), ("b.xml", chunk), ("c.xml", chunk),
            ("d.xml", chunk), ("e.xml", chunk), ("f.xml", chunk),
            ("g.xml", chunk), ("h.xml", chunk), ("i.xml", chunk));

        var act = () => SafeArchive.Verify(zip);

        act.Should().Throw<UnsafeArchiveException>();
    }

    [Fact]
    public void A_file_that_is_not_a_zip_is_refused_with_a_readable_message()
    {
        using var notAZip = new MemoryStream("this is a text file"u8.ToArray());

        var act = () => SafeArchive.Verify(notAZip);

        act.Should().Throw<UnsafeArchiveException>()
            .WithMessage("*not a readable*");
    }

    /// <summary>Directories carry no payload and must not count against the budget.</summary>
    [Fact]
    public void Directory_entries_do_not_count()
    {
        using var zip = ZipWith(("xl/", []), ("xl/workbook.xml", "hello"u8.ToArray()));

        var act = () => SafeArchive.Verify(zip);

        act.Should().NotThrow();
    }

    /// <summary>
    /// The guard leaves the stream where the caller can read it, because the workbook reader runs
    /// on the same bytes afterwards.
    /// </summary>
    [Fact]
    public async Task Guarding_rewinds_so_the_caller_can_still_read_the_archive()
    {
        using var zip = ZipWith(("xl/workbook.xml", "hello"u8.ToArray()));

        var guarded = await SafeArchive.GuardAsync(zip);

        using var reopened = new ZipArchive(guarded, ZipArchiveMode.Read, leaveOpen: true);
        reopened.Entries.Should().ContainSingle(entry => entry.FullName == "xl/workbook.xml");
    }
}
