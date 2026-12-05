using AuditNode.Infrastructure.Security;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Security;

/// <summary>
/// The guard wraps an upload so it can be read twice: once to prove the archive is safe, once by
/// the workbook reader. A non-seekable stream is buffered — and the buffering path used to dispose
/// the caller's stream, which killed the request body before the reader ever saw it. That surfaced
/// as a 500 on every corrupt-file upload, where the correct answer is a 400.
/// </summary>
public sealed class SafeArchiveGuardTests
{
    /// <summary>A stream that cannot seek, like the request body.</summary>
    private sealed class ForwardOnlyStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public bool Disposed { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Disposed) throw new ObjectDisposedException(nameof(ForwardOnlyStream));
            var remaining = data.Length - _position;
            if (remaining <= 0) return 0;
            var take = Math.Min(count, remaining);
            Array.Copy(data, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task A_non_seekable_upload_is_buffered_and_returned_readable()
    {
        using var zip = new MemoryStream();
        using (var writer = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var entry = writer.CreateEntry("hello.txt");
            await using var entryStream = entry.Open();
            await entryStream.WriteAsync("content"u8.ToArray());
        }
        zip.Position = 0;

        var source = new ForwardOnlyStream(zip.ToArray());
        await using var guarded = await SafeArchive.GuardAsync(source);

        guarded.CanSeek.Should().BeTrue("the caller needs to read it again");
        guarded.Position = 0;
        var buffer = new byte[64];
        var read = await guarded.ReadAsync(buffer);
        read.Should().BeGreaterThan(0, "the buffered copy must still contain the upload");
    }

    /// <summary>
    /// The caller owns the stream it handed in. Disposing it inside the guard means the calling
    /// code — the controller, here — is left holding a dead stream, and any later read throws.
    /// </summary>
    [Fact]
    public async Task Guarding_a_non_seekable_stream_does_not_dispose_the_callers_stream()
    {
        using var zip = new MemoryStream();
        using (var writer = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var entry = writer.CreateEntry("a.txt");
            await using var entryStream = entry.Open();
            await entryStream.WriteAsync("x"u8.ToArray());
        }

        var source = new ForwardOnlyStream(zip.ToArray());
        await using (var guarded = await SafeArchive.GuardAsync(source))
        {
            guarded.CanSeek.Should().BeTrue();
        }

        source.Disposed.Should().BeFalse("the guard borrows the stream; it does not own it");
    }
}
