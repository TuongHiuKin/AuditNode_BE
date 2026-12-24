using AuditNode.Application.DTOs;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Services;

/// <summary>
/// BE-157: labelIds is part of the cursor fingerprint, but a request that does not send it must
/// keep the fingerprint it had before the filter existed, so cursors already handed out stay
/// valid. The two hex values below are the fingerprints of the tree before labelIds was added.
/// </summary>
public sealed class CatalogFilterFingerprintTests
{
    private const string ResourcesWithoutFilters =
        "26cfecce93944448cc358e0334ed31e4dfc3bc7c9dc8523a079fa33827bc4578";

    private const string SearchWithoutFilters =
        "cd6972e072c971da162925210d160f78d28c75446b59ecebba7ed19abef9d69b";

    [Fact]
    public void A_resources_request_without_label_ids_keeps_the_fingerprint_it_had_before_the_filter()
    {
        CatalogFilterFingerprint.Resources(null, null, null).Should().Be(ResourcesWithoutFilters);
        CatalogFilterFingerprint.Resources(null, null, null, null).Should().Be(ResourcesWithoutFilters);
        CatalogFilterFingerprint.Resources(null, null, null, []).Should().Be(ResourcesWithoutFilters);
        CatalogFilterFingerprint.Applications(null, null).Should().Be(ResourcesWithoutFilters);
    }

    [Fact]
    public void A_search_request_without_label_ids_keeps_the_fingerprint_it_had_before_the_filter()
    {
        CatalogFilterFingerprint.Search("q").Should().Be(SearchWithoutFilters);
        CatalogFilterFingerprint.Search("q", null, null, null, []).Should().Be(SearchWithoutFilters);
    }

    [Fact]
    public void Label_ids_change_the_fingerprint_and_ignore_order_and_repetition()
    {
        var first = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var second = Guid.Parse("00000000-0000-0000-0000-000000000002");

        var ordered = CatalogFilterFingerprint.Resources(null, null, null, [first, second]);
        var reordered = CatalogFilterFingerprint.Resources(null, null, null, [second, first, second]);

        ordered.Should().NotBe(ResourcesWithoutFilters);
        reordered.Should().Be(ordered);
        CatalogFilterFingerprint.Search("q", null, null, null, [first]).Should().NotBe(SearchWithoutFilters);
    }
}
