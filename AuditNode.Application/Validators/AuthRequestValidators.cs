using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using FluentValidation;
using RegisterRequestDto = AuditNode.Application.DTOs.RegisterRequestDto;

namespace AuditNode.Application.Validators;

/// <summary>
/// Registration input, checked before the identity layer sees it.
///
/// Without this, an over-long username reached the database and a weak password reached Identity,
/// which answers with a rule name the API cannot map to a field. Validating here lets the response
/// name the offending input directly.
/// </summary>
public sealed class RegisterRequestDtoValidator : AbstractValidator<RegisterRequestDto>
{
    /// <summary>
    /// Mirrors the length ASP.NET Core Identity enforces so the API refuses before the store does.
    /// The value matches the configured policy in Program.cs.
    /// </summary>
    public const int MinimumPasswordLength = 8;

    public RegisterRequestDtoValidator()
    {
        RuleFor(request => request.Username)
            .NotEmpty()
            .MaximumLength(FieldLimits.Short);

        RuleFor(request => request.Email)
            .NotEmpty()
            .MaximumLength(FieldLimits.Email)
            .EmailAddress();

        RuleFor(request => request.Password)
            .NotEmpty()
            .MinimumLength(MinimumPasswordLength)
            .MaximumLength(FieldLimits.Password);
    }
}

/// <summary>
/// Same rules for an administrator creating an identity: the same store, the same policy, so the
/// same refusal has to happen before the request reaches it.
/// </summary>
public sealed class CreateIdentityAdminUserDtoValidator : AbstractValidator<CreateIdentityAdminUserDto>
{
    public CreateIdentityAdminUserDtoValidator()
    {
        RuleFor(request => request.Username)
            .NotEmpty()
            .MaximumLength(FieldLimits.Short);

        RuleFor(request => request.Email)
            .NotEmpty()
            .MaximumLength(FieldLimits.Email)
            .EmailAddress();

        RuleFor(request => request.Password)
            .NotEmpty()
            .MinimumLength(RegisterRequestDtoValidator.MinimumPasswordLength)
            .MaximumLength(FieldLimits.Password);
    }
}
