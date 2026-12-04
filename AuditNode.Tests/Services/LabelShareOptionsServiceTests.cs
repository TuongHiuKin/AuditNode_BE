using AuditNode.Application.Interfaces;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace AuditNode.Tests.Services;

public sealed class LabelShareOptionsServiceTests
{
    /// <summary>
    /// Only a complete username or a complete email address matches. Prefix and substring matching
    /// would let the owner of any label page through the whole account directory one letter at a
    /// time, so "team-alice" and "alice.ops" must not come back when the caller typed "alice".
    /// </summary>
    [Fact]
    public async Task Owner_receives_only_enabled_exactly_matching_users_and_never_self()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();

        var candidates = new[]
        {
            new IdentityAdminUserDto("substring", "team-alice", "team-alice@example.test", true),
            new IdentityAdminUserDto("prefix", "alice.ops", "alice.ops@example.test", true),
            new IdentityAdminUserDto("exact-name", "Alice", "alice@example.test", true),
            // Owned by the actor, so the "never self" rule is what removes it.
            new IdentityAdminUserDto("owner", "alice", "self@example.test", true),
            new IdentityAdminUserDto("disabled", "alice", "disabled@example.test", false),
        };

        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.ListUsersAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(candidates);

        var byUsername = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "alice", 0, 20);

        byUsername.Should().NotBeNull();
        byUsername!.Users.Select(user => user.Id).Should().Equal("exact-name");
        byUsername.SharesAllOwnerResources.Should().BeFalse();

        // A complete address matches too. A fragment of one does not, which is what stops the
        // endpoint from confirming whether an address exists.
        var byEmail = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "alice@example.test", 0, 20);

        byEmail!.Users.Select(user => user.Id).Should().Equal("exact-name");

        var byFragment = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "alice@example", 0, 20);

        byFragment!.Users.Should().BeEmpty();
    }

    /// <summary>
    /// The response must not carry the address back. It is accepted as input to identify the person,
    /// but echoing it confirms which accounts exist and reveals an address the caller did not know.
    /// </summary>
    [Fact]
    public async Task The_email_address_is_never_returned()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();
        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.ListUsersAsync("alice", 0, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new("exact", "alice", "alice@example.test", true)]);

        var result = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "alice", 0, 20);

        result!.Users.Should().ContainSingle();
        result.Users[0].Username.Should().Be("alice");
        // The DTO has no email member anymore; this guards the contract at the serialised shape.
        System.Text.Json.JsonSerializer.Serialize(result.Users[0])
            .Should().NotContain("alice@example.test");
    }

    [Fact]
    public async Task Non_owner_cannot_enumerate_the_identity_directory()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();
        var identities = new Mock<IIdentityAdminService>(MockBehavior.Strict);

        var result = await Service(context, identities.Object, "editor")
            .GetAsync(label.Id, "alice", 0, 20);

        result.Should().BeNull();
        identities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Owner_label_returns_explicit_all_owner_resources_warning_metadata()
    {
        await using var context = Context();
        var label = Label("owner", LabelKinds.Owner);
        context.Labels.Add(label);
        await context.SaveChangesAsync();
        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.ListUsersAsync("alice", 0, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "alice", 0, 20);

        result!.SharesAllOwnerResources.Should().BeTrue();
        result.WarningCode.Should().Be("owner_label_shares_all_owner_resources");
    }

    [Fact]
    public async Task Service_defensively_caps_directory_results_to_twenty()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();
        var identities = new Mock<IIdentityAdminService>();
        // Every candidate matches exactly, which is what lets the cap be the only thing that
        // limits the result. Distinct addresses so the email branch of the match also applies.
        identities.Setup(service => service.ListUsersAsync("user", 0, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 50)
                .Select(index => new IdentityAdminUserDto(
                    $"id-{index}", "user", $"user{index}@example.test", true))
                .ToList());

        var result = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "user", 0, 99);

        result!.Users.Should().HaveCount(20);
    }

    private static LabelShareOptionsService Service(
        AuditDbContext context,
        IIdentityAdminService identities,
        string userId)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(service => service.UserId).Returns(userId);
        return new LabelShareOptionsService(context, identities, currentUser.Object);
    }

    private static AuditDbContext Context()
    {
        return new AuditDbContext(
            new DbContextOptionsBuilder<AuditDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    }

    private static Label Label(string owner, string kind = LabelKinds.Business) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner,
        Key = "domain", Value = Guid.NewGuid().ToString("N"), Kind = kind,
        IsProtected = kind == LabelKinds.Owner
    };
}
