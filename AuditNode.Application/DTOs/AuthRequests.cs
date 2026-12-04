using System.ComponentModel.DataAnnotations;

namespace AuditNode.Application.DTOs;

public sealed class LoginRequestDto
{
    [Required]
    public string Username { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;
}

public sealed class RegisterRequestDto
{
    [Required]
    [MaxLength(FieldLimits.Short)]
    public string Username { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [MaxLength(FieldLimits.Email)]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MaxLength(FieldLimits.Password)]
    public string Password { get; set; } = string.Empty;
}
