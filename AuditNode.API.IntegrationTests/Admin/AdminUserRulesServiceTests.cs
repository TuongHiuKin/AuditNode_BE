using System.Security.Claims;
using AuditNode.Application.DTOs;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Admin;

/// <summary>
/// The identity administration service on its own, with the real store behind it.
///
/// The acting user reaches the service through <see cref="ICurrentUserService"/>, which reads the
/// authenticated principal off the request. A call made with no request behind it therefore has
/// no acting user, which is the case these tests are about; where one is needed the test supplies
/// it as a claim-bearing <see cref="HttpContext"/>.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class AdminUserRulesServiceTests(RealIdentityAdminFactory factory)
    : IClassFixture<RealIdentityAdminFactory>
{
    [Theory]
    [InlineData("lock")]
    [InlineData("demote")]
    [InlineData("delete")]
    public async Task An_administrator_cannot_act_on_the_own_account_through_the_service(string action)
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, $"svc-self-{action}", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, $"svc-self-{action}-keeper", systemAdmin: true);

        await using var scope = factory.Services.CreateAsyncScope();
        using var acting = ActAs(scope.ServiceProvider, actor.Id);
        var service = scope.ServiceProvider.GetRequiredService<IdentityAuthService>();

        var act = () => MutateAsync(service, action, actor.Id);

        await act.Should().ThrowAsync<IdentityConflictException>();
        var state = await AdminUserTestData.ReadAsync(factory.Services, actor.Id);
        state.Should().NotBeNull();
        state!.Enabled.Should().BeTrue();
        state.IsSystemAdmin.Should().BeTrue();
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("demote")]
    [InlineData("delete")]
    public async Task An_administrative_change_without_an_acting_user_is_refused(string action)
    {
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, $"svc-nobody-{action}", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, $"svc-nobody-{action}-keeper", systemAdmin: true);

        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IdentityAuthService>();

        var act = () => MutateAsync(service, action, target.Id);

        await act.Should().ThrowAsync<IdentityConflictException>();
        var state = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        state.Should().NotBeNull();
        state!.Enabled.Should().BeTrue();
        state.IsSystemAdmin.Should().BeTrue();
    }

    [Fact]
    public async Task Unlocking_a_user_without_an_acting_user_is_not_refused()
    {
        var target = await AdminUserTestData.CreateAccountAsync(
            factory.Services, "svc-unlock", systemAdmin: false, enabled: false);

        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IdentityAuthService>();

        await service.SetEnabledAsync(target.Id, enabled: true);

        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Promoting_a_user_without_an_acting_user_is_not_refused()
    {
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "svc-promote");

        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IdentityAuthService>();

        await service.SetSystemAdminAsync(target.Id, enabled: true);

        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.IsSystemAdmin.Should().BeTrue();
    }

    private static Task MutateAsync(IdentityAuthService service, string action, string targetId) => action switch
    {
        "lock" => service.SetEnabledAsync(targetId, enabled: false),
        "demote" => service.SetSystemAdminAsync(targetId, enabled: false),
        _ => service.DeleteUserAsync(targetId),
    };

    /// <summary>Puts the acting user on the request the service reads it from, and takes it off again.</summary>
    private static IDisposable ActAs(IServiceProvider provider, string userId)
    {
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)], "test")),
        };
        return new ResetHttpContext(accessor);
    }

    private sealed class ResetHttpContext(IHttpContextAccessor accessor) : IDisposable
    {
        public void Dispose() => accessor.HttpContext = null;
    }
}
