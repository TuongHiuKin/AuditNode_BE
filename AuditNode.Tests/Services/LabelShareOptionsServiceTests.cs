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
    /// The service keeps two rules of its own — drop the actor, drop disabled accounts — and hands
    /// the matching to the identity layer, which is the only place that can compare against the
    /// normalised columns. Stubbing the lookup with a mixed set is what makes those two rules
    /// observable; the matching itself is tested where it lives.
    /// </summary>
    [Fact]
    public async Task Results_exclude_the_actor_and_disabled_accounts()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();

        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.FindUsersByExactIdentityAsync(
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                // Owned by the actor, so the "never self" rule is what removes it.
                new IdentityAdminUserDto("owner", "alice", "self@example.test", true),
                new IdentityAdminUserDto("disabled", "alice", "disabled@example.test", false),
                new IdentityAdminUserDto("other", "alice", "other@example.test", true),
            ]);

        var result = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "alice", 0, 20);

        result.Should().NotBeNull();
        result!.Users.Select(user => user.Id).Should().Equal("other");
        result.SharesAllOwnerResources.Should().BeFalse();
    }

    [Fact]
    public async Task The_email_address_is_never_returned()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();
        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.FindUsersByExactIdentityAsync("alice", It.IsAny<CancellationToken>()))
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
    public async Task A_different_case_finds_the_same_person()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();

        // The lookup itself is case-insensitive; this pins that the service does not narrow the
        // result afterwards with an ordinal comparison, which is what made "Alice" return nothing
        // when the account was "alice".
        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.FindUsersByExactIdentityAsync("Alice", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new("id-alice", "alice", "alice@example.test", true)]);

        var result = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "Alice", 0, 20);

        result!.Users.Select(user => user.Username).Should().Equal("alice");
    }

    /// <summary>
    /// The directory scan behind the old implementation took the first hundred substring matches
    /// and filtered them afterwards, so a short username could be pushed out of the window by a
    /// crowd of longer names containing the same letters. An exact lookup has no window to fall out
    /// of; this pins that the term reaches it untouched.
    /// </summary>
    [Fact]
    public async Task A_short_username_is_found_even_with_many_similar_names()
    {
        await using var context = Context();
        var label = Label("owner");
        context.Labels.Add(label);
        await context.SaveChangesAsync();

        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.FindUsersByExactIdentityAsync("bob", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new("id-bob", "bob", "bob@example.test", true)]);

        var result = await Service(context, identities.Object, "owner")
            .GetAsync(label.Id, "bob", 0, 20);

        result!.Users.Select(user => user.Username).Should().Equal("bob");
        identities.Verify(
            service => service.FindUsersByExactIdentityAsync("bob", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Owner_label_returns_explicit_all_owner_resources_warning_metadata()
    {
        await using var context = Context();
        var label = Label("owner", LabelKinds.Owner);
        context.Labels.Add(label);
        await context.SaveChangesAsync();
        var identities = new Mock<IIdentityAdminService>();
        identities.Setup(service => service.FindUsersByExactIdentityAsync("alice", It.IsAny<CancellationToken>()))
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
        identities.Setup(service => service.FindUsersByExactIdentityAsync("user", It.IsAny<CancellationToken>()))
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
