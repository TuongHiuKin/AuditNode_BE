using AuditNode.Application.DTOs;
using FluentValidation;

namespace AuditNode.Application.Validators;

/// <summary>
/// The endpoint of a third-party service is rendered as a link on the topology canvas and in the
/// details panel, so whatever scheme it carries becomes a scheme a browser will act on. Accepting
/// any string means an endpoint recorded as javascript: or data: turns a catalog entry into
/// stored script that runs the next time anybody clicks it.
///
/// Only schemes that identify a network service are accepted, plus a bare host — the form most
/// people type. Everything else is refused at the edge, where the caller can be told which field
/// is wrong.
/// </summary>
public static class EndpointPolicy
{
    private static readonly string[] AllowedSchemes = ["http", "https", "tcp", "grpc"];

    /// <summary>
    /// A bare hostname or host:port carries no scheme and needs no further check.
    /// </summary>
    public static bool IsAllowed(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return true;

        var value = endpoint.Trim();

        // A colon can be a port separator, a scheme, or the start of an IPv6 literal. Only treat it
        // as a scheme when what precedes it is a plain name and what follows is not a number.
        var separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0)
        {
            // No scheme: a host, host:port, or IPv6 literal. Refuse anything that looks like a
            // scheme anyway, e.g. "javascript:alert(1)" which has a colon but no "//".
            var colon = value.IndexOf(':');
            if (colon > 0 && colon + 1 < value.Length && !char.IsDigit(value[colon + 1]) && value[colon + 1] != '/')
                return false;

            return !value.Any(char.IsWhiteSpace) && !value.Any(char.IsControl);
        }

        var scheme = value[..separator];
        return AllowedSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase)
            && value.Length > separator + 3;
    }

    public static string Describe() =>
        $"The endpoint must be a host, host:port, or one of the schemes {string.Join(", ", AllowedSchemes)}.";
}

public sealed class CreateExternalServiceDtoValidator : AbstractValidator<CreateExternalServiceDto>
{
    public CreateExternalServiceDtoValidator()
    {
        RuleFor(request => request.Name).NotEmpty().MaximumLength(FieldLimits.Name);
        RuleFor(request => request.Kind).NotEmpty().MaximumLength(FieldLimits.Short);
        RuleFor(request => request.Environment).NotEmpty().MaximumLength(FieldLimits.State);
        RuleFor(request => request.Provider).MaximumLength(FieldLimits.Name);
        RuleFor(request => request.Protocol).MaximumLength(FieldLimits.Short);
        RuleFor(request => request.Notes).MaximumLength(FieldLimits.Icon);
        RuleFor(request => request.Endpoint)
            .MaximumLength(FieldLimits.Icon)
            .Must(EndpointPolicy.IsAllowed)
            .WithMessage(EndpointPolicy.Describe());
    }
}

/// <summary>
/// The update model leaves a field unchanged when it is null, so the same check runs only when the
/// caller actually supplies a value.
/// </summary>
public sealed class UpdateExternalServiceDtoValidator : AbstractValidator<UpdateExternalServiceDto>
{
    public UpdateExternalServiceDtoValidator()
    {
        RuleFor(request => request.Name).MaximumLength(FieldLimits.Name);
        RuleFor(request => request.Kind).MaximumLength(FieldLimits.Short);
        RuleFor(request => request.Environment).MaximumLength(FieldLimits.State);
        RuleFor(request => request.Provider).MaximumLength(FieldLimits.Name);
        RuleFor(request => request.Protocol).MaximumLength(FieldLimits.Short);
        RuleFor(request => request.Notes).MaximumLength(FieldLimits.Icon);
        RuleFor(request => request.Endpoint)
            .MaximumLength(FieldLimits.Icon)
            .Must(EndpointPolicy.IsAllowed)
            .WithMessage(EndpointPolicy.Describe())
            .When(request => request.Endpoint is not null);
    }
}
