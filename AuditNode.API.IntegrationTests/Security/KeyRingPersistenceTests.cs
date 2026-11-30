using AuditNode.API.Security;
using AuditNode.Application.Interfaces;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuditNode.API.IntegrationTests.Security;

/// <summary>
/// The pagination cursor is a Data Protection payload. Before the key ring was persisted,
/// every process start minted fresh keys, so a cursor handed to a client stopped working the
/// moment the API restarted, and a second instance could not read the first instance's cursors.
/// These tests build two independent service providers over one key directory: each provider
/// stands in for a process. If the ring were in-memory this would fail.
/// </summary>
public sealed class KeyRingPersistenceTests : IDisposable
{
    private readonly string _keysPath = Path.Combine(Path.GetTempPath(), $"auditnode-keys-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_keysPath)) Directory.Delete(_keysPath, recursive: true);
    }

    private ServiceProvider BuildProvider()
    {
        Directory.CreateDirectory(_keysPath);
        var services = new ServiceCollection();
        services
            .AddDataProtection()
            .SetApplicationName("AuditNode")
            .PersistKeysToFileSystem(new DirectoryInfo(_keysPath));
        services.AddSingleton<ICatalogCursorProtector, DataProtectionCatalogCursorProtector>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void A_cursor_survives_a_process_restart()
    {
        string protectedCursor;
        using (var first = BuildProvider())
        {
            protectedCursor = first.GetRequiredService<ICatalogCursorProtector>().Protect("cursor-payload-1");
        }

        // A new provider stands in for a restarted process. Same keys directory, new object graph.
        using var second = BuildProvider();
        var roundTripped = second.GetRequiredService<ICatalogCursorProtector>().Unprotect(protectedCursor);

        roundTripped.Should().Be("cursor-payload-1");
    }

    [Fact]
    public void Two_instances_can_read_each_others_cursors()
    {
        using var instanceA = BuildProvider();
        using var instanceB = BuildProvider();

        var fromA = instanceA.GetRequiredService<ICatalogCursorProtector>().Protect("issued-by-a");
        var fromB = instanceB.GetRequiredService<ICatalogCursorProtector>().Protect("issued-by-b");

        instanceB.GetRequiredService<ICatalogCursorProtector>().Unprotect(fromA).Should().Be("issued-by-a");
        instanceA.GetRequiredService<ICatalogCursorProtector>().Unprotect(fromB).Should().Be("issued-by-b");
    }

    [Fact]
    public void A_cursor_from_a_foreign_key_ring_is_rejected()
    {
        var otherPath = Path.Combine(Path.GetTempPath(), $"auditnode-other-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(otherPath);
            var services = new ServiceCollection();
            services.AddDataProtection().SetApplicationName("AuditNode").PersistKeysToFileSystem(new DirectoryInfo(otherPath));
            services.AddSingleton<ICatalogCursorProtector, DataProtectionCatalogCursorProtector>();
            using var other = services.BuildServiceProvider();
            var foreignCursor = other.GetRequiredService<ICatalogCursorProtector>().Protect("secret");

            using var ours = BuildProvider();
            var act = () => ours.GetRequiredService<ICatalogCursorProtector>().Unprotect(foreignCursor);

            act.Should().Throw<Exception>("a payload from another key ring must not decrypt");
        }
        finally
        {
            if (Directory.Exists(otherPath)) Directory.Delete(otherPath, recursive: true);
        }
    }
}
