using System.Text.RegularExpressions;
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
    /// A hostname: labels of letters, digits and hyphens, separated by dots. Underscores are not
    /// legal in a hostname but appear in real internal names, so they are tolerated.
    /// </summary>
    private const string HostPattern = @"[A-Za-z0-9](?:[A-Za-z0-9_\-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9_\-]{0,61}[A-Za-z0-9])?)*";

    /// <summary>A port is 1-65535, so leading zeros and 0 are refused along with everything else.</summary>
    private const string PortPattern = @"(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5])";

    /// <summary>
    /// A bare endpoint: a host, host:port, or a bracketed IPv6 literal with an optional port.
    /// Anchored, so nothing may follow the port.
    /// </summary>
    private static readonly Regex BareEndpoint = new(
        $@"^(?:{HostPattern}|\[[0-9A-Fa-f:.]+\])(?::{PortPattern})?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The part after an allowed scheme. Deliberately loose about path and query — a caller may
    /// record a health endpoint — but it may not contain whitespace, control characters, or a
    /// quote that would break out of the attribute it is rendered into.
    /// </summary>
    private static readonly Regex SchemeBody = new(
        @"^[^\s\x00-\x1F\x7F""'<>`\\]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// True when the value is one the app can render as a network endpoint.
    ///
    /// The earlier version decided "is this a scheme?" by looking at the character after the colon
    /// and treating a digit as a port. That accepted `javascript:1;alert(1)`: the digit made it
    /// look like a port, and everything after the semicolon came along. Matching the permitted
    /// shapes exactly is the only version that does not have to enumerate what to reject.
    /// </summary>
    public static bool IsAllowed(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return true;

        var value = endpoint.Trim();

        var separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0)
            return BareEndpoint.IsMatch(value);

        var scheme = value[..separator];
        if (!AllowedSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase))
            return false;

        var body = value[(separator + 3)..];
        if (body.Length == 0) return false;

        // "http://:8080" has an authority but no host.
        var authority = body.Split('/', 2)[0];
        if (authority.Length == 0 || authority.StartsWith(':')) return false;

        return SchemeBody.IsMatch(body);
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
