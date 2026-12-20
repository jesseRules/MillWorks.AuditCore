using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Interfaces;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.Abstractions.Services;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Services.Core;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.Options;

namespace MillWorks.AuditCore.Tests.Middleware;

/// <summary>
/// AuditContextMiddleware tests.
/// </summary>
[TestFixture]
public class AuditContextMiddlewareTests
{
    private IAuditContext _auditContext = null!;
    private Mock<ILogger<AuditContextMiddleware>> _mockLogger = null!;
    private Mock<IRequestAuditDispatcher> _mockRequestAuditDispatcher = null!;
    private Mock<IAuditEventFactory> _mockAuditEventFactory = null!;
    private DefaultHttpContext _httpContext = null!;
    private AuditContextMiddleware _middleware = null!;
    private readonly List<ServiceProvider> _providers = [];

    [SetUp]
    public void Setup()
    {
        _auditContext = new AuditContext();
        _providers.Clear();
        _mockLogger = new Mock<ILogger<AuditContextMiddleware>>();
        _mockRequestAuditDispatcher = new Mock<IRequestAuditDispatcher>();
        _mockAuditEventFactory = new Mock<IAuditEventFactory>();
        _mockAuditEventFactory
            .Setup(x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()))
            .Returns((string eventType, object? target, string _) => new AuditEvent
            {
                EventType = eventType,
                Target = target != null ? new AuditTarget { New = target } : null
            });

        _middleware = CreateMiddleware();

        _httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };
    }

    [TearDown]
    public void TearDown()
    {
        _auditContext.Clear();
        foreach (var p in _providers)
            p.Dispose();
        _providers.Clear();
    }

    /// <summary>
    /// Builds a request service provider containing a real <see cref="AuditDbContext"/>
    /// (InMemory) so the middleware's <c>RequestServices.GetService&lt;AuditDbContext&gt;()</c>
    /// resolves a context whose request-scoped properties we can assert against.
    /// </summary>
    private AuditDbContext RegisterAuditDbContextInRequestServices()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AuditDbContext>(o =>
            o.UseInMemoryDatabase($"MiddlewareBridge_{Guid.NewGuid()}")
                .ConfigureWarnings(static w =>
                {
                    w.Ignore(InMemoryEventId.TransactionIgnoredWarning);
                    w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning);
                }));

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        _httpContext.RequestServices = provider;
        return provider.GetRequiredService<AuditDbContext>();
    }

    private AuditContextMiddleware CreateMiddleware(AuditMiddlewareOptions? options = null)
    {
        return new AuditContextMiddleware(
            _auditContext,
            _mockAuditEventFactory.Object,
            _mockRequestAuditDispatcher.Object,
            Options.Create(options ?? new AuditMiddlewareOptions()),
            _mockLogger.Object);
    }

    [Test]
    public async Task InvokeAsync_PopulatesAuditContext()
    {
        _httpContext.TraceIdentifier = "test-trace-id";
        _httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.100");
        _httpContext.Request.Headers["User-Agent"] = "Mozilla/5.0";
        _httpContext.Request.Path = "/api/test";
        _httpContext.Request.Method = "GET";

        string? capturedCorrelationId = null;
        string? capturedIpAddress = null;
        string? capturedUserAgent = null;
        string? capturedRequestPath = null;
        string? capturedRequestMethod = null;

        Task Next(HttpContext ctx)
        {
            capturedCorrelationId = _auditContext.CorrelationId;
            capturedIpAddress = _auditContext.IpAddress;
            capturedUserAgent = _auditContext.UserAgent;
            capturedRequestPath = _auditContext.RequestPath;
            capturedRequestMethod = _auditContext.RequestMethod;
            return Task.CompletedTask;
        }

        await _middleware.InvokeAsync(_httpContext, Next);

        Assert.That(capturedCorrelationId, Is.EqualTo("test-trace-id"));
        Assert.That(capturedIpAddress, Is.EqualTo("192.168.1.100"));
        Assert.That(capturedUserAgent, Is.EqualTo("Mozilla/5.0"));
        Assert.That(capturedRequestPath, Is.EqualTo("/api/test"));
        Assert.That(capturedRequestMethod, Is.EqualTo("GET"));
    }

    [Test]
    public async Task InvokeAsync_WithAuthenticatedUser_PopulatesUserInfo()
    {
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "user123"),
            new Claim(ClaimTypes.Email, "user@example.com"),
            new Claim(ClaimTypes.Name, "Test User"),
            new Claim("AppUserId", userId.ToString()),
            new Claim("TenantId", tenantId.ToString())
        };

        _httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuthType"));
        _httpContext.Request.Path = "/api/test";

        string? capturedAspNetUserId = null;
        string? capturedUserEmail = null;
        string? capturedUserFullName = null;
        Guid? capturedUserId = null;
        Guid? capturedTenantId = null;

        Task Next(HttpContext ctx)
        {
            capturedAspNetUserId = _auditContext.AspNetUserId;
            capturedUserEmail = _auditContext.UserEmail;
            capturedUserFullName = _auditContext.UserFullName;
            capturedUserId = _auditContext.UserId;
            capturedTenantId = _auditContext.TenantId;
            return Task.CompletedTask;
        }

        await _middleware.InvokeAsync(_httpContext, Next);

        Assert.That(capturedAspNetUserId, Is.EqualTo("user123"));
        Assert.That(capturedUserEmail, Is.EqualTo("user@example.com"));
        Assert.That(capturedUserFullName, Is.EqualTo("Test User"));
        Assert.That(capturedUserId, Is.EqualTo(userId));
        Assert.That(capturedTenantId, Is.EqualTo(tenantId));
    }

    [Test]
    public async Task InvokeAsync_WithAnonymousUser_DoesNotSetUserInfo()
    {
        _httpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        _httpContext.Request.Path = "/api/test";

        string? capturedAspNetUserId = null;
        string? capturedUserEmail = null;
        Guid? capturedUserId = null;

        Task Next(HttpContext ctx)
        {
            capturedAspNetUserId = _auditContext.AspNetUserId;
            capturedUserEmail = _auditContext.UserEmail;
            capturedUserId = _auditContext.UserId;
            return Task.CompletedTask;
        }

        await _middleware.InvokeAsync(_httpContext, Next);

        Assert.That(capturedAspNetUserId, Is.Null);
        Assert.That(capturedUserEmail, Is.Null);
        Assert.That(capturedUserId, Is.Null);
    }

    [Test]
    public async Task InvokeAsync_AuthenticatedWithAppUserId_BridgesCurrentUserIdToDbContext()
    {
        // The interceptor reads AuditDbContext.CurrentUserId for FERPA consent
        // verification and to stamp UserId on audit envelopes. The middleware must
        // bridge the authenticated principal onto the context — prefer AppUserId.
        var appUserId = Guid.NewGuid();
        var dbContext = RegisterAuditDbContextInRequestServices();

        _httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "aspnet-user-1"),
                new Claim("AppUserId", appUserId.ToString())
            ],
            "TestAuthType"));
        _httpContext.Request.Path = "/api/test";

        await _middleware.InvokeAsync(_httpContext, static _ => Task.CompletedTask);

        Assert.That(dbContext.CurrentUserId, Is.EqualTo(appUserId.ToString()));
    }

    [Test]
    public async Task InvokeAsync_AuthenticatedWithoutAppUserId_BridgesAspNetUserIdToDbContext()
    {
        // No AppUserId claim — fall back to the ASP.NET identity id so the
        // authenticated user is still visible to consent enforcement.
        var dbContext = RegisterAuditDbContextInRequestServices();

        _httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "aspnet-user-1")],
            "TestAuthType"));
        _httpContext.Request.Path = "/api/test";

        await _middleware.InvokeAsync(_httpContext, static _ => Task.CompletedTask);

        Assert.That(dbContext.CurrentUserId, Is.EqualTo("aspnet-user-1"));
    }

    [Test]
    public async Task InvokeAsync_AnonymousUser_LeavesDbContextCurrentUserIdNull()
    {
        var dbContext = RegisterAuditDbContextInRequestServices();

        _httpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        _httpContext.Request.Path = "/api/test";

        await _middleware.InvokeAsync(_httpContext, static _ => Task.CompletedTask);

        Assert.That(dbContext.CurrentUserId, Is.Null);
    }

    [Test]
    public async Task InvokeAsync_WithExcludedPath_DoesNotCreateRequestAuditEvent()
    {
        _httpContext.Request.Path = "/health";
        _httpContext.Request.Method = "GET";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        _mockAuditEventFactory.Verify(
            x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()),
            Times.Never);
        _mockRequestAuditDispatcher.Verify(
            x => x.DispatchAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task InvokeAsync_ExcludedPathMatchesSegmentBoundary_NotBarePrefix()
    {
        _middleware = CreateMiddleware(new AuditMiddlewareOptions
        {
            ExcludedPaths = ["/test"]
        });

        _httpContext.Request.Path = "/testimonials";
        _httpContext.Request.Method = "POST";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        _mockAuditEventFactory.Verify(
            x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()),
            Times.Once);
    }

    [Test]
    public async Task InvokeAsync_ExcludedPathWithSubpath_IsExcluded()
    {
        _middleware = CreateMiddleware(new AuditMiddlewareOptions
        {
            ExcludedPaths = ["/test"]
        });

        _httpContext.Request.Path = "/test/subpath";
        _httpContext.Request.Method = "POST";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        _mockAuditEventFactory.Verify(
            x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()),
            Times.Never);
    }

    [Test]
    public async Task InvokeAsync_WithConfiguredExcludedReadPath_DoesNotCreateRequestAuditEvent()
    {
        _middleware = CreateMiddleware(new AuditMiddlewareOptions
        {
            ExcludedReadPaths = ["/api/v1/feedback/dashboard"]
        });

        _httpContext.Request.Path = "/api/v1/feedback/dashboard/top-pages";
        _httpContext.Request.Method = "GET";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        _mockAuditEventFactory.Verify(
            x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()),
            Times.Never);
        _mockRequestAuditDispatcher.Verify(
            x => x.DispatchAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task InvokeAsync_WithOptionsRequest_DoesNotCreateRequestAuditEvent()
    {
        _httpContext.Request.Path = "/api/test";
        _httpContext.Request.Method = "OPTIONS";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        _mockAuditEventFactory.Verify(
            x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()),
            Times.Never);
    }

    [Test]
    public async Task InvokeAsync_WithAuditWritesOnly_SkipsGetRequests()
    {
        _middleware = CreateMiddleware(new AuditMiddlewareOptions
        {
            AuditWritesOnly = true
        });

        _httpContext.Request.Path = "/api/test";
        _httpContext.Request.Method = "GET";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        _mockAuditEventFactory.Verify(
            x => x.CreateEvent(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<string>()),
            Times.Never);
        _mockRequestAuditDispatcher.Verify(
            x => x.DispatchAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task InvokeAsync_WithAuditedRequest_DispatchesCompletedAuditEvent()
    {
        _httpContext.Request.Path = "/api/orders/123";
        _httpContext.Request.Method = "POST";
        _httpContext.Response.StatusCode = StatusCodes.Status201Created;

        AuditEvent? dispatchedEvent = null;
        _mockRequestAuditDispatcher
            .Setup(x => x.DispatchAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()))
            .Callback((AuditEvent evt, CancellationToken _) => dispatchedEvent = evt)
            .Returns(ValueTask.CompletedTask);

        Task Next(HttpContext ctx)
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            return Task.CompletedTask;
        }

        await _middleware.InvokeAsync(_httpContext, Next);

        Assert.That(dispatchedEvent, Is.Not.Null);
        Assert.That(dispatchedEvent!.EventType, Is.EqualTo("Http.POST"));
        Assert.That(dispatchedEvent.EndDate, Is.Not.Null);
        Assert.That(dispatchedEvent.Duration, Is.Not.Null);
        Assert.That(dispatchedEvent.CustomFields["StatusCode"], Is.EqualTo(StatusCodes.Status201Created));
        Assert.That(dispatchedEvent.CustomFields.ContainsKey("ElapsedMs"), Is.True);
    }

    [Test]
    public async Task InvokeAsync_ClearsContextAfterRequest()
    {
        _httpContext.TraceIdentifier = "test-trace-id";
        _httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.1.100");
        _httpContext.Request.Path = "/api/test";

        Task Next(HttpContext ctx) => Task.CompletedTask;

        await _middleware.InvokeAsync(_httpContext, Next);

        Assert.That(_auditContext.CorrelationId, Is.Null);
        Assert.That(_auditContext.IpAddress, Is.Null);
        Assert.That(_auditContext.UserAgent, Is.Null);
        Assert.That(_auditContext.RequestPath, Is.Null);
        Assert.That(_auditContext.RequestMethod, Is.Null);
    }

    [Test]
    public async Task InvokeAsync_WhenExceptionOccurs_StillClearsContext()
    {
        _httpContext.TraceIdentifier = "test-trace-id";
        _httpContext.Request.Path = "/api/test";

        RequestDelegate next = static _ => throw new Exception("Test exception");

        await Assert.ThrowsAsync<Exception>(async () =>
            await _middleware.InvokeAsync(_httpContext, next));

        Assert.That(_auditContext.CorrelationId, Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RequestOwnership_OnlyUsesPostAuthorizationFeatureEvenOnFailure(bool authorized)
    {
        var owner = Guid.NewGuid();
        _httpContext.Request.Path = "/api/orders";
        _httpContext.Request.Method = "POST";
        _httpContext.Request.Headers["X-Tenant-Id"] = Guid.NewGuid().ToString();
        AuditEvent? dispatched = null;
        _mockRequestAuditDispatcher
            .Setup(x => x.DispatchAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()))
            .Callback((AuditEvent evt, CancellationToken _) => dispatched = evt)
            .Returns(ValueTask.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _middleware.InvokeAsync(_httpContext, ctx =>
        {
            if (authorized) ctx.Features.Set(new AuthorizedAuditTenant(owner));
            throw new InvalidOperationException("fixture");
        }));
        Assert.That(dispatched, Is.Not.Null);
        Assert.That(dispatched!.CustomFields.TryGetValue("TenantId", out var value), Is.EqualTo(authorized));
        if (authorized) Assert.That(value, Is.EqualTo(owner));
    }

    private async Task<AuditEvent> DispatchWithUserSetDownstream(ClaimsPrincipal? user,
        AuditMiddlewareOptions? options = null)
    {
        _httpContext.Request.Path = "/api/orders";
        _httpContext.Request.Method = "POST";
        AuditEvent? dispatched = null;
        _mockRequestAuditDispatcher
            .Setup(x => x.DispatchAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()))
            .Callback((AuditEvent evt, CancellationToken _) => dispatched = evt)
            .Returns(ValueTask.CompletedTask);

        await CreateMiddleware(options).InvokeAsync(_httpContext, ctx =>
        {
            // Authentication placed after this middleware sets the user here.
            if (user != null) ctx.User = user;
            return Task.CompletedTask;
        });

        Assert.That(dispatched, Is.Not.Null);
        return dispatched!;
    }

    private static ClaimsPrincipal SignedIn(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "fixture"));

    [Test]
    public async Task RequestEvent_TakesTheUserAuthenticatedLaterInThePipeline()
    {
        var appUser = Guid.NewGuid();
        var dispatched = await DispatchWithUserSetDownstream(SignedIn(
            new Claim(ClaimTypes.NameIdentifier, "identity-7"),
            new Claim(ClaimTypes.Email, "pat@example.test"),
            new Claim(ClaimTypes.Name, "Pat Example"),
            new Claim("AppUserId", appUser.ToString())));

        Assert.That(dispatched.Environment.UserName, Is.EqualTo("pat@example.test"));
        Assert.That(dispatched.CustomFields["UserEmail"], Is.EqualTo("pat@example.test"));
        Assert.That(dispatched.CustomFields["AspNetUserId"], Is.EqualTo("identity-7"));
        Assert.That(dispatched.CustomFields["UserFullName"], Is.EqualTo("Pat Example"));
        Assert.That(dispatched.CustomFields["UserId"], Is.EqualTo(appUser));
    }

    [Test]
    public async Task RequestEvent_ReadsTheUserIdFromTheConfiguredClaim()
    {
        var user = Guid.NewGuid();
        var dispatched = await DispatchWithUserSetDownstream(
            SignedIn(new Claim(ClaimTypes.NameIdentifier, user.ToString()), new Claim(ClaimTypes.Email, "")),
            new AuditMiddlewareOptions { UserIdClaimType = ClaimTypes.NameIdentifier });

        Assert.That(dispatched.CustomFields["UserId"], Is.EqualTo(user));
        Assert.That(dispatched.CustomFields["AspNetUserId"], Is.EqualTo(user.ToString()));
        Assert.That(dispatched.CustomFields.ContainsKey("UserEmail"), Is.False);
    }

    [Test]
    public async Task RequestEvent_WithoutTheConfiguredClaim_StoresNoUserId()
    {
        var dispatched = await DispatchWithUserSetDownstream(
            SignedIn(new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())));

        Assert.That(dispatched.CustomFields.ContainsKey("UserId"), Is.False);
    }

    [Test]
    public async Task RequestEvent_ForARequestThatNeverAuthenticates_KeepsNoUser()
    {
        var dispatched = await DispatchWithUserSetDownstream(user: null);

        Assert.That(dispatched.CustomFields.ContainsKey("UserId"), Is.False);
        Assert.That(dispatched.CustomFields.ContainsKey("AspNetUserId"), Is.False);
        Assert.That(dispatched.CustomFields.ContainsKey("UserEmail"), Is.False);
    }
}
