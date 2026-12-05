using AuditNode.Application.DTOs;
using AuditNode.Application.Validators;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Validation;

/// <summary>
/// The server write DTOs are the widest surface in the app: OsType, Environment and Status are
/// free text on the wire and unconstrained in the database, so nothing stops a megabyte-long value
/// being stored and then breaking rendering and export for everyone who reads the inventory.
///
/// These tests pin that the three fields are bounded, on both the create and the update path — the
/// update path is easy to forget, and it is the one that edits an existing row.
/// </summary>
public sealed class ServerDtoLengthTests
{
    private static CreateServerDto ValidCreate() => new()
    {
        Hostname = "web-01",
        IpAddress = "10.0.0.5",
        OsType = "Linux",
        Environment = "Production",
        Status = "Active",
        DatacenterId = Guid.NewGuid(),
        Labels = [],
    };

    private static UpdateServerDto ValidUpdate() => new()
    {
        Hostname = "web-01",
        IpAddress = "10.0.0.5",
        OsType = "Linux",
        Environment = "Production",
        Status = "Active",
        DatacenterId = Guid.NewGuid(),
        Labels = [],
    };

    [Fact]
    public void A_valid_server_passes_both_validators()
    {
        new CreateServerDtoValidator().Validate(ValidCreate()).IsValid.Should().BeTrue();
        new UpdateServerDtoValidator().Validate(ValidUpdate()).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("OsType")]
    [InlineData("Environment")]
    [InlineData("Status")]
    public void Create_refuses_an_over_long_free_text_field(string field)
    {
        var dto = ValidCreate();
        var tooLong = new string('x', FieldLimits.Short + 1);

        switch (field)
        {
            case "OsType": dto.OsType = tooLong; break;
            case "Environment": dto.Environment = tooLong; break;
            case "Status": dto.Status = tooLong; break;
        }

        var result = new CreateServerDtoValidator().Validate(dto);

        result.IsValid.Should().BeFalse($"{field} has no column limit, so the DTO has to bound it");
        result.Errors.Should().Contain(error => error.PropertyName == field);
    }

    [Theory]
    [InlineData("OsType")]
    [InlineData("Environment")]
    [InlineData("Status")]
    public void Update_refuses_an_over_long_free_text_field(string field)
    {
        var dto = ValidUpdate();
        var tooLong = new string('x', FieldLimits.Short + 1);

        switch (field)
        {
            case "OsType": dto.OsType = tooLong; break;
            case "Environment": dto.Environment = tooLong; break;
            case "Status": dto.Status = tooLong; break;
        }

        var result = new UpdateServerDtoValidator().Validate(dto);

        result.IsValid.Should().BeFalse("the update path edits the same row and needs the same bound");
        result.Errors.Should().Contain(error => error.PropertyName == field);
    }

    /// <summary>
    /// The bound must not be so tight that real values break: the longest plausible OS string is a
    /// few dozen characters, well inside the limit.
    /// </summary>
    [Fact]
    public void A_long_but_realistic_value_is_still_accepted()
    {
        var dto = ValidCreate();
        dto.OsType = "Red Hat Enterprise Linux 9.4 (Plow) x86_64";
        dto.Environment = "Pre-production";
        dto.Status = "Decommissioning";

        new CreateServerDtoValidator().Validate(dto).IsValid.Should().BeTrue();
    }
}
