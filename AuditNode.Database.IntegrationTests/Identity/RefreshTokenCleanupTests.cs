using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Database.IntegrationTests.Identity;

/// <summary>
/// Expired refresh tokens are only dead weight, but a row that expired inside the retention
/// window still has to answer a reuse check, and a revoked row has to stay until it expires.
/// These tests state each boundary against real PostgreSQL, because the purge uses a set-based
/// delete that the in-memory provider does not implement.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Trait("Suite", "RefreshTokenCleanup")]
[Collection(PostgreSqlCollection.Name)]
public sealed class RefreshTokenCleanupTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 3, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    [Fact]
    public async Task Only_tokens_expired_beyond_the_retention_are_deleted()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await PostgreSqlTestEnvironment.MigrateDatabaseAsync(database.ConnectionString);
        await using var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);

        var pastRetention = Token("past-retention", Now - Retention - TimeSpan.FromHours(1));
        var withinRetention = Token("within-retention", Now - TimeSpan.FromHours(1));
        var revokedNotExpired = Token("revoked", Now + TimeSpan.FromDays(5));
        revokedNotExpired.RevokedAt = Now - TimeSpan.FromDays(1);
        var live = Token("live", Now + TimeSpan.FromDays(5));
        context.RefreshTokens.AddRange(pastRetention, withinRetention, revokedNotExpired, live);
        await context.SaveChangesAsync();

        var deleted = await RefreshTokenCleanup.PurgeExpiredAsync(context, Now, Retention);

        deleted.Should().Be(1);
        var remaining = await context.RefreshTokens.AsNoTracking()
            .Select(token => token.TokenHash).ToListAsync();
        remaining.Should().BeEquivalentTo(
            ["within-retention", "revoked", "live"],
            "an expired token inside the window is still needed to detect reuse");
    }

    [Fact]
    public async Task A_backlog_larger_than_one_batch_is_emptied()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await PostgreSqlTestEnvironment.MigrateDatabaseAsync(database.ConnectionString);
        await using var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);

        var expired = Enumerable.Range(0, RefreshTokenCleanup.BatchSize + 5)
            .Select(index => Token($"expired-{index}", Now - Retention - TimeSpan.FromDays(1)))
            .ToList();
        context.RefreshTokens.AddRange(expired);
        await context.SaveChangesAsync();

        var deleted = await RefreshTokenCleanup.PurgeExpiredAsync(context, Now, Retention);

        deleted.Should().Be(RefreshTokenCleanup.BatchSize + 5);
        (await context.RefreshTokens.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_revoked_token_inside_its_lifetime_is_kept()
    {
        await using var database = await PostgreSqlTestEnvironment.CreateMigrationDatabaseAsync();
        await PostgreSqlTestEnvironment.MigrateDatabaseAsync(database.ConnectionString);
        await using var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);

        var revoked = Token("revoked", Now + TimeSpan.FromHours(1));
        revoked.RevokedAt = Now - TimeSpan.FromMinutes(5);
        revoked.ReplacedByTokenHash = "successor";
        context.RefreshTokens.Add(revoked);
        await context.SaveChangesAsync();

        var deleted = await RefreshTokenCleanup.PurgeExpiredAsync(context, Now, Retention);

        deleted.Should().Be(0);
        (await context.RefreshTokens.CountAsync()).Should().Be(1);
    }

    private static RefreshToken Token(string hash, DateTimeOffset expiresAt) => new()
    {
        Id = Guid.NewGuid(),
        FamilyId = Guid.NewGuid(),
        UserId = "cleanup-test-user",
        TokenHash = hash,
        CreatedAt = expiresAt - TimeSpan.FromDays(14),
        ExpiresAt = expiresAt,
    };
}
