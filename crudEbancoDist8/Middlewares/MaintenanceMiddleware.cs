using crudEbancoDist8.Extensions;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace crudEbancoDist8.Middlewares;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class MaintenanceReadAttribute : Attribute;

internal sealed class MaintenanceMiddleware(RequestDelegate next)
{
    internal const string CorsPolicy = "FrontendPolicy";
    internal const string ProblemType = "urn:codigo-dos-bares:maintenance";

    public async Task InvokeAsync(HttpContext context, ICorsService cors, ICorsPolicyProvider policies)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<MaintenanceReadAttribute>() is not null)
        {
            if (context.Request.Method == HttpMethods.Get)
            {
                await next(context);
                return;
            }

            if (context.Request.Method == HttpMethods.Options &&
                context.Request.Headers.Origin.Count == 1 &&
                context.Request.Headers.AccessControlRequestMethod.Count == 1 &&
                context.Request.Headers.AccessControlRequestMethod[0] == HttpMethods.Get)
            {
                var policy = await policies.GetPolicyAsync(context, CorsPolicy);
                if (policy is not null)
                {
                    var result = cors.EvaluatePolicy(context, policy);
                    if (result.IsPreflightRequest && result.IsOriginAllowed)
                    {
                        cors.ApplyResult(result, context.Response);
                        context.Response.StatusCode = StatusCodes.Status204NoContent;
                        return;
                    }
                }
            }
        }

        if (context.Request.Method != HttpMethods.Options && context.Request.Headers.Origin.Count == 1)
        {
            var policy = await policies.GetPolicyAsync(context, CorsPolicy);
            if (policy is not null)
                cors.ApplyResult(cors.EvaluatePolicy(context, policy), context.Response);
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.CacheControl = "no-store";
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Type = ProblemType,
            Title = "Serviço em manutenção."
        };
        problem.Extensions["traceId"] = RequestTrace.GetId(context);
        await context.Response.WriteAsJsonAsync(problem, options: null,
            contentType: "application/problem+json", context.RequestAborted);
    }
}
