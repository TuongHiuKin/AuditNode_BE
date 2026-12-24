using AuditNode.API.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuditNode.Tests.Controllers;

/// <summary>
/// BE-157: the label filter is published on the four catalog reads that accept it, as a repeated
/// query parameter. The generated OpenAPI document is built from ApiExplorer, so a parameter the
/// explorer does not list is a filter a generated client never sees.
/// </summary>
public sealed class LabelIdsQueryParameterTests
{
    [Theory]
    [InlineData(nameof(ServersController), nameof(ServersController.GetServers))]
    [InlineData(nameof(ApplicationsController), nameof(ApplicationsController.GetApplications))]
    [InlineData(nameof(InventorySearchController), nameof(InventorySearchController.Search))]
    [InlineData(nameof(TopologyController), nameof(TopologyController.GetDependencyMap))]
    public void ApiExplorer_declares_label_ids_as_a_query_parameter(string controller, string action)
    {
        var description = Describe(controller, action);

        var parameter = description.ParameterDescriptions.SingleOrDefault(item => item.Name == "labelIds");

        parameter.Should().NotBeNull("labelIds is a query parameter of this read");
        parameter!.Source.Should().Be(BindingSource.Query);
        typeof(IEnumerable<Guid>).IsAssignableFrom(parameter.Type)
            .Should().BeTrue("labelIds carries the label ids returned by GET /api/v1/labels");
    }

    private static ApiDescription Describe(string controller, string action)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddApplicationPart(typeof(LabelGrantsController).Assembly);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Single(item =>
                item.ActionDescriptor.RouteValues["controller"] == controller.Replace("Controller", string.Empty) &&
                item.ActionDescriptor.RouteValues["action"] == action);
    }
}
