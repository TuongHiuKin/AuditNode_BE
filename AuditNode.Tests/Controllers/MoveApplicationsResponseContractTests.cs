using AuditNode.API.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuditNode.Tests.Controllers;

/// <summary>
/// The two deployment-move endpoints are new routes on <see cref="ApplicationsController"/>. OpenAPI
/// is built from ApiExplorer metadata, so the declaration of each route is pinned by its template:
/// both take a body, both declare a typed 200, the move declares 409 with the item list it refuses
/// into, and the refusals are described with the body the controller actually returns.
/// </summary>
public sealed class MoveApplicationsResponseContractTests
{
    private const string PreviewRoute = "api/v1/applications/deployments/move/preview";
    private const string MoveRoute = "api/v1/applications/deployments/move";

    [Fact]
    public void ApiExplorer_describes_the_preview_route_with_a_typed_200_and_the_refusal_statuses()
    {
        var description = DescriptionFor(PreviewRoute);
        var responses = ResponsesOf(description);

        Typed(responses, StatusCodes.Status200OK).Should().BeTrue("preview answers the item list");
        responses.Should().ContainSingle(response =>
            response.StatusCode == StatusCodes.Status400BadRequest && response.ResponseType == typeof(ProblemDetails));
        responses.Should().ContainSingle(response =>
            response.StatusCode == StatusCodes.Status404NotFound && response.ResponseType == typeof(ProblemDetails));
        responses.Should().ContainSingle(response =>
            response.StatusCode == StatusCodes.Status500InternalServerError && response.ResponseType == typeof(ProblemDetails));
        description.ParameterDescriptions.Should().Contain(parameter => parameter.Source == BindingSource.Body);
    }

    [Fact]
    public void ApiExplorer_describes_the_move_route_with_409_carrying_the_same_item_list_as_the_200()
    {
        var description = DescriptionFor(MoveRoute);
        var responses = ResponsesOf(description);

        Typed(responses, StatusCodes.Status200OK).Should().BeTrue("the move answers the item list");
        Typed(responses, StatusCodes.Status409Conflict).Should().BeTrue("a conflict answers the same item list");
        var ok = responses.Single(response => response.StatusCode == StatusCodes.Status200OK);
        var conflict = responses.Single(response => response.StatusCode == StatusCodes.Status409Conflict);
        conflict.ResponseType.Should().Be(ok.ResponseType);
        responses.Should().ContainSingle(response =>
            response.StatusCode == StatusCodes.Status400BadRequest && response.ResponseType == typeof(ProblemDetails));
        responses.Should().Contain(response => response.StatusCode == StatusCodes.Status403Forbidden);
        responses.Should().ContainSingle(response =>
            response.StatusCode == StatusCodes.Status404NotFound && response.ResponseType == typeof(ProblemDetails));
        responses.Should().ContainSingle(response =>
            response.StatusCode == StatusCodes.Status500InternalServerError && response.ResponseType == typeof(ProblemDetails));
        description.ParameterDescriptions.Should().Contain(parameter => parameter.Source == BindingSource.Body);
    }

    private static bool Typed(IReadOnlyList<ApiResponse> responses, int statusCode) =>
        responses.Any(response => response.StatusCode == statusCode &&
                                  response.ResponseType != typeof(void) &&
                                  response.ResponseType != typeof(ProblemDetails));

    private static ApiDescription DescriptionFor(string route)
    {
        var matches = AllDescriptions()
            .Where(description => Normalize(description.RelativePath) == Normalize(route))
            .ToList();
        matches.Should().ContainSingle($"the API declares the route {route}");
        return matches[0];
    }

    private static IReadOnlyList<ApiDescription> AllDescriptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddApplicationPart(typeof(ApplicationsController).Assembly);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .ToList();
    }

    private static string Normalize(string? path) =>
        (path ?? string.Empty).Split('?')[0].Trim('/').ToLowerInvariant();

    private static List<ApiResponse> ResponsesOf(ApiDescription description) =>
        description.SupportedResponseTypes
            .Select(response => new ApiResponse(response.StatusCode, response.Type ?? typeof(void)))
            .ToList();

    private sealed record ApiResponse(int StatusCode, Type ResponseType);
}
