using System.IO.Compression;
using System.Security.Cryptography;

namespace AuditNode.Infrastructure.Security;

/// <summary>
/// Reads an uploaded Office workbook without trusting anything it declares about itself.
///
/// A .xlsx is a zip. The central directory carries an uncompressed size for every entry, and that
/// number is written by whoever produced the file: a 40 KB upload can claim to expand into 10 GB,
/// and a library that allocates from the header will happily try. The only reliable size is the one
/// measured while decompressing, which is what this does — entries are read through a counting
/// stream and abandoned the moment the running total passes the budget.
///
/// The cap is on the total across entries, not per entry, because the attack does not need one
/// large member: ten thousand modest ones exhaust memory just as well.
/// </summary>
public static class SafeArchive
{
    /// <summary>
    /// Ceiling on the decompressed bytes this reader will produce. An inventory sheet with 5,000
    /// rows of these columns is well under 5 MB even with shared strings and styles, so 50 MB leaves
    /// room for formatting an honest file will never use and still refuses a bomb.
    /// </summary>
    public const long MaxUncompressedBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Wraps the upload so the same bytes can be read twice: once to establish the archive is safe,
    /// once by the workbook reader. The stream is rewound, not copied.
    /// </summary>
    public static async Task<Stream> GuardAsync(Stream upload, CancellationToken cancellationToken = default)
    {
        if (!upload.CanSeek)
        {
            // Buffering is bounded by MaxUncompressedBytes + 1 below, so this cannot grow without
            // limit either.
            //
            // The upload is borrowed, not owned: the caller still holds it and may dispose of it
            // (or, in the controller's case, still be inside its `await using`). Disposing it here
            // closed the request body before the workbook reader could read it, which is why a
            // corrupt upload answered 500 instead of 400.
            var buffered = new MemoryStream();
            await CopyBoundedAsync(upload, buffered, MaxUncompressedBytes + 1, cancellationToken);
            buffered.Position = 0;
            upload = buffered;
        }

        var start = upload.Position;
        Verify(upload);
        upload.Position = start;
        return upload;
    }

    /// <summary>
    /// Throws <see cref="UnsafeArchiveException"/> when the archive expands past the budget or
    /// cannot be read as a zip at all.
    /// </summary>
    public static void Verify(Stream seekableArchive)
    {
        long total = 0;
        try
        {
            using var archive = new ZipArchive(seekableArchive, ZipArchiveMode.Read, leaveOpen: true);

            foreach (var entry in archive.Entries)
            {
                // Directories carry no payload.
                if (entry.FullName.EndsWith('/')) continue;

                using var entryStream = entry.Open();
                total += MeasureBounded(entryStream, MaxUncompressedBytes - total);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException)
        {
            // ZipArchive reports a malformed archive as any of these depending on how far it got:
            // InvalidDataException for a bad signature, IOException for a truncated stream, and
            // ArgumentException for a nonsensical entry header. All three mean the same thing to
            // the caller — this is not a workbook we can read — and none of them should escape as a
            // server error.
            throw new UnsafeArchiveException("The uploaded file is not a readable .xlsx workbook.");
        }
    }

    private static long MeasureBounded(Stream stream, long remaining)
    {
        if (remaining <= 0)
            throw new UnsafeArchiveException("The uploaded workbook expands to more data than this service accepts.");

        var buffer = new byte[81_920];
        long read = 0;
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            read += count;
            if (read > remaining)
                throw new UnsafeArchiveException("The uploaded workbook expands to more data than this service accepts.");
        }

        return read;
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[81_920];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += count;
            if (total > limit)
                throw new UnsafeArchiveException("The uploaded workbook is larger than this service accepts.");
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
    }
}

/// <summary>The upload is not a safe or readable workbook; no part of it was trusted.</summary>
public sealed class UnsafeArchiveException(string message) : Exception(message);
