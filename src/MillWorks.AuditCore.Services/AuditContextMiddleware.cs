using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Interfaces;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Services.Models;
using MillWorks.AuditCore.Services.Options;
using MillWorks.AuditCore.Services.Interfaces;

namespace MillWorks.AuditCore.Services.Core;

/// <summary>
/// Middleware to populate audit context for each request.
/// </summary>
public sealed class AuditContextMiddleware(
    IAuditContext auditContext,
    IAuditEventFactory auditEventFactory,
    IRequestAuditDispatcher requestAuditDispatcher,
    IOptions<AuditMiddlewareOptions> options,
    ILogger<AuditContextMiddleware> logger)
    : IMiddleware
{
    private const string _correlationIdHeader = "X-Correlation-Id";
    private const int _maxCorrelationIdLength = 128;

    /// <summary>
    /// Invoke the middleware to populate audit context and create audit scope if needed.
    /// </summary>
    /// <param name="context"></param>
    /// <param name="next"></param>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            PopulateAuditContext(context);

            // Pipe scoped request state to the DbContext so the singleton interceptor
            // can read it via eventData.Context in SavingChanges.
            var dbContext = context.RequestServices.GetService<AuditDbContext>();
            if (dbContext != null)
            {
                dbContext.CurrentCorrelationId = auditContext.CorrelationId;
                dbContext.CurrentIpAddress = auditContext.IpAddress;
                dbContext.CurrentUserAgent = auditContext.UserAgent;
                // Bridge the authenticated user onto the DbContext so the singleton
                // interceptor can stamp UserId on audit envelopes and verify FERPA
                // consent. Prefer the primary business identifier (AppUserId); fall
                // back to the ASP.NET identity id when no AppUserId claim is present.
                dbContext.CurrentUserId = auditContext.UserId?.ToString() ?? auditContext.AspNetUserId;
                dbContext.ScopedServiceProvider = context.RequestServices;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error populating audit context for request {Path}", context.Request.Path);
        }

        AuditEvent? requestAuditEvent = null;

        if (ShouldAuditRequest(context))
        {
            try
            {
                requestAuditEvent = auditEventFactory.CreateEvent($"Http.{context.Request.Method}",
                    new RequestAuditTarget
                    {
                        Path = context.Request.Path.ToString(),
                        HasQueryString = context.Request.QueryString.HasValue,
                        UserAgent = context.Request.Headers["User-Agent"].ToString()
                    });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create request audit event for request {Path}", context.Request.Path);
            }
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            if (requestAuditEvent != null)
            {
                try
                {
                    // Downstream authentication and authorization run after early capture.
                    requestAuditEvent.CustomFields.Remove("TenantId");
                    if (context.Features.Get<AuthorizedAuditTenant>() is { TenantId: var owner } && owner != Guid.Empty)
                        requestAuditEvent.CustomFields["TenantId"] = owner;
                    ApplyAuthenticatedUser(context.User, requestAuditEvent);
                    requestAuditEvent.EndDate = DateTimeOffset.UtcNow;
                    requestAuditEvent.CalculateDuration();
                    requestAuditEvent.CustomFields["StatusCode"] = context.Response.StatusCode;
                    requestAuditEvent.CustomFields["ElapsedMs"] =
                        Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

                    await requestAuditDispatcher.DispatchAsync(requestAuditEvent, CancellationToken.None);
                }
                catch (OperationCanceledException ex)
                {
                    logger.LogWarning(ex,
                        "Request audit dispatch was canceled for request {Path} under overflow policy {OverflowPolicy} ({PolicyDetail})",
                        context.Request.Path,
                        options.Value.OverflowPolicy,
                        PolicyDetail(options.Value.OverflowPolicy));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "Error dispatching request audit for request {Path} under overflow policy {OverflowPolicy} ({PolicyDetail})",
                        context.Request.Path,
                        options.Value.OverflowPolicy,
                        PolicyDetail(options.Value.OverflowPolicy));
                }
            }

            try
            {
                auditContext.Clear();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error clearing audit context for request {Path}", context.Request.Path);
            }
        }

        static string PolicyDetail(RequestAuditOverflowPolicy policy) => policy switch
        {
            RequestAuditOverflowPolicy.Throw => "swallowed; dispatcher raised overflow",
            RequestAuditOverflowPolicy.DropAndLog => "swallowed; event dropped per policy",
            RequestAuditOverflowPolicy.RouteToDeadLetter => "swallowed; dispatcher owns DLQ routing",
            _ => "swallowed; unknown policy"
        };
    }

    /// <summary>
    /// Populate audit context from HTTP context including user identity.
    /// IMPORTANT: Place UseMillWorksAudit() after UseAuthentication() in the pipeline
    /// to ensure context.User is populated when this runs.
    /// </summary>
    /// <param name="context"></param>
    private void PopulateAuditContext(HttpContext context)
    {
        auditContext.CorrelationId = ResolveCorrelationId(context);

        auditContext.IpAddress = context.Connection.RemoteIpAddress?.ToString();
        auditContext.UserAgent = context.Request.Headers["User-Agent"].ToString();
        auditContext.RequestPath = context.Request.Path.ToString();
        auditContext.RequestMethod = context.Request.Method;

        if (ReadUser(context.User) is not { } user) return;

        auditContext.AspNetUserId = user.AspNetUserId;
        auditContext.UserEmail = user.Name;
        auditContext.UserFullName = user.FullName;
        if (user.UserId is { } userId)
            auditContext.UserId = userId;

        Claim? tenantIdClaim = context.User.FindFirst("TenantId");
        if (tenantIdClaim != null && Guid.TryParse(tenantIdClaim.Value, out Guid tenantId))
        {
            auditContext.TenantId = tenantId;
        }

        logger.LogDebug("Audit context populated for authenticated user {UserId}", auditContext.AspNetUserId);
    }

    /// <summary>
    /// The request event is created before the rest of the pipeline runs. When authentication runs
    /// after this middleware, the user is only known once the request has completed, so the event
    /// takes its user from the principal the pipeline ended with.
    /// </summary>
    private void ApplyAuthenticatedUser(ClaimsPrincipal principal, AuditEvent auditEvent)
    {
        if (ReadUser(principal) is not { } user) return;

        if (user.AspNetUserId != null)
            auditEvent.CustomFields["AspNetUserId"] = user.AspNetUserId;
        if (user.UserId is { } userId)
            auditEvent.CustomFields["UserId"] = userId;
        if (user.FullName != null)
            auditEvent.CustomFields["UserFullName"] = user.FullName;
        if (user.Name != null)
        {
            auditEvent.CustomFields["UserEmail"] = user.Name;
            auditEvent.Environment.UserName = user.Name;
        }
    }

    private RequestUser? ReadUser(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true) return null;

        Guid? userId = Guid.TryParse(principal.FindFirst(options.Value.UserIdClaimType)?.Value, out Guid parsed)
            ? parsed
            : null;
        return new RequestUser(
            Present(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value),
            userId,
            Present(principal.FindFirst(ClaimTypes.Email)?.Value) ?? Present(principal.Identity.Name),
            Present(principal.FindFirst(ClaimTypes.Name)?.Value));

        static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private readonly record struct RequestUser(string? AspNetUserId, Guid? UserId, string? Name, string? FullName);

    private string ResolveCorrelationId(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue(_correlationIdHeader, out var headerValues))
        {
            foreach (string? candidate in from rawValue in headerValues
                     where !string.IsNullOrWhiteSpace(rawValue)
                     select rawValue?.Trim())
            {
                if (IsSafeCorrelationId(candidate))
                    return candidate;

                logger.LogWarning(
                    "Malformed {HeaderName} header on request {Path}. Falling back to trace identifier.",
                    _correlationIdHeader,
                    context.Request.Path);

                break;
            }
        }

        // Upstream middleware may have copied the rejected header into TraceIdentifier.
        var fallback = context.TraceIdentifier;
        if (string.IsNullOrWhiteSpace(fallback) || !IsSafeCorrelationId(fallback))
            context.TraceIdentifier = fallback = Guid.NewGuid().ToString("N");

        return fallback;
    }

    private static bool IsSafeCorrelationId(string value)
    {
        return value.Length <= _maxCorrelationIdLength &&
               value.All(static c => !char.IsControl(c));
    }

    /// <summary>
    /// Should this request be audited?
    /// </summary>
    /// <param name="context"></param>
    /// <returns></returns>
    private bool ShouldAuditRequest(HttpContext context)
    {
        if (HttpMethods.IsOptions(context.Request.Method))
            return false;

        string path = context.Request.Path.ToString();

        if (options.Value.AuditWritesOnly &&
            (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        {
            return false;
        }

        if (IsExcludedPath(path, options.Value.ExcludedPaths))
            return false;

        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
            IsExcludedPath(path, options.Value.ExcludedReadPaths))
        {
            return false;
        }

        return true;
    }

    private static bool IsExcludedPath(string path, IEnumerable<string> excludedPrefixes)
    {
        foreach (var excluded in excludedPrefixes)
        {
            if (string.IsNullOrEmpty(excluded))
                continue;

            if (path.Equals(excluded, StringComparison.OrdinalIgnoreCase))
                return true;

            if (path.StartsWith(excluded, StringComparison.OrdinalIgnoreCase) &&
                path.Length > excluded.Length &&
                path[excluded.Length] == '/')
            {
                return true;
            }
        }

        return false;
    }
}


/// <summary>Request-local ownership recorded by the host after authorization.</summary>
public sealed record AuthorizedAuditTenant(Guid TenantId);
