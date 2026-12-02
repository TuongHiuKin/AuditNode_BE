using System.ComponentModel.DataAnnotations;

namespace AuditNode.Application.DTOs;

public class CreateServerDto
{
    public Guid DatacenterId { get; set; }
    [MaxLength(FieldLimits.IpAddress)]
    public string IpAddress { get; set; } = string.Empty;
    [MaxLength(FieldLimits.Name)]
    public string Hostname { get; set; } = string.Empty;
    [MaxLength(FieldLimits.Short)]
    public string OsType { get; set; } = string.Empty;
    [MaxLength(FieldLimits.State)]
    public string Environment { get; set; } = string.Empty;
    [MaxLength(FieldLimits.Name)]
    public string Datacenter { get; set; } = string.Empty;
    [MaxLength(FieldLimits.State)]
    public string Status { get; set; } = string.Empty;
    public List<LabelDto> Labels { get; set; } = new();
}
