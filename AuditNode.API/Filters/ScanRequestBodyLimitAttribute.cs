using AuditNode.API.Controllers;
using AuditNode.API.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AuditNode.API.Filters;

/// <summary>
/// Answers 413 as Problem Details when the web server refuses a scan body over
/// <see cref="InventoryScanController.MaxScanBytes"/>. On this runtime the exception handler
/// middleware turns a body size refusal into 500, so the scan controller maps it itself.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ScanRequestBodyLimitAttribute : Attribute, IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
            return;

        var problem = ApiProblem.Create(
            context.HttpContext,
            StatusCodes.Status413PayloadTooLarge,
            "The project scan body is too large.");
        problem.Detail =
            $"A project scan accepts at most {InventoryScanController.MaxScanBytes / 1024 / 1024} MB of body.";
        context.Result = new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status413PayloadTooLarge,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}
