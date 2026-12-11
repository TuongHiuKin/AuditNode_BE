using Microsoft.Extensions.Options;

namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// Surfaces <see cref="RuntimeProbeOptions.Validate"/> through the options pipeline, so
/// <c>ValidateOnStart</c> refuses to start the API with an unusable <c>RuntimeProbe</c>
/// section and reports every offending value at once.
/// </summary>
public sealed class RuntimeProbeOptionsValidator : IValidateOptions<RuntimeProbeOptions>
{
    public ValidateOptionsResult Validate(string? name, RuntimeProbeOptions options)
    {
        var errors = options.Validate();
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
