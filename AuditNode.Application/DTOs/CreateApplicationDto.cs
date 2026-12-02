using System.ComponentModel.DataAnnotations;

namespace AuditNode.Application.DTOs;

public class CreateApplicationDto
{
    [MaxLength(FieldLimits.Short)]
    public string AppCode { get; set; } = string.Empty;
    [MaxLength(FieldLimits.Name)]
    public string AppName { get; set; } = string.Empty;
    [MaxLength(FieldLimits.Team)]
    public string OwnerTeam { get; set; } = string.Empty;
    [MaxLength(FieldLimits.State)]
    public string? Risk { get; set; }
    [MaxLength(FieldLimits.Icon)]
    public string? Icon { get; set; }
    [MaxLength(FieldLimits.TechStack)]
    public string? TechStack { get; set; }
    public List<LabelDto> Labels { get; set; } = new();
    public CreateApplicationDeploymentDto? Deployment { get; set; }
}

public class CreateApplicationDeploymentDto
{
    public Guid ServerId { get; set; }
    public int PortNumber { get; set; }
    public string Protocol { get; set; } = "TCP";
}
