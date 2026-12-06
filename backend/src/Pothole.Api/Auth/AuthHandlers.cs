using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pothole.Api.Data;

namespace Pothole.Api.Auth;

public static class AuthConstants
{
    public const string DeviceScheme = "DeviceKey";
    public const string AdminScheme = "AdminKey";
    public const string DeviceHeader = "X-Device-Key";
    public const string AdminHeader = "X-Admin-Key";

    public const string DevicePolicy = "Device";
    public const string AdminPolicy = "Admin";
    public const string ReaderPolicy = "Reader";

    public const string DeviceIdClaim = "device_id";
}

/// <summary>Authenticates edge devices by their per-device API key.</summary>
public sealed class DeviceKeyAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    PotholeDbContext db)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(AuthConstants.DeviceHeader, out var values))
            return AuthenticateResult.NoResult();

        var key = values.ToString();
        if (!ApiKeys.TryGetPrefix(key, out var prefix))
            return AuthenticateResult.Fail("Malformed device key.");

        var device = await db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.ApiKeyPrefix == prefix, Context.RequestAborted);

        if (device is null || !ApiKeys.Matches(key, device.ApiKeyHash))
            return AuthenticateResult.Fail("Invalid device key.");
        if (!device.IsActive)
            return AuthenticateResult.Fail("Device is deactivated.");

        var identity = new ClaimsIdentity(
        [
            new Claim(AuthConstants.DeviceIdClaim, device.Id.ToString()),
            new Claim(ClaimTypes.Name, device.Name),
            new Claim(ClaimTypes.Role, "device"),
        ], Scheme.Name);

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}

/// <summary>
/// Shared-secret operator authentication. Intended as a bootstrap mechanism; production
/// deployments should put operators behind Microsoft Entra ID (see docs/security.md).
/// </summary>
public sealed class AdminKeyAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<AuthOptions> authOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var configured = authOptions.Value.AdminApiKey;
        if (string.IsNullOrWhiteSpace(configured) ||
            !Request.Headers.TryGetValue(AuthConstants.AdminHeader, out var values))
            return Task.FromResult(AuthenticateResult.NoResult());

        var provided = SHA256.HashData(Encoding.UTF8.GetBytes(values.ToString()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        if (!CryptographicOperations.FixedTimeEquals(provided, expected))
            return Task.FromResult(AuthenticateResult.Fail("Invalid admin key."));

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "admin"),
            new Claim(ClaimTypes.Role, "admin"),
        ], Scheme.Name);

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
