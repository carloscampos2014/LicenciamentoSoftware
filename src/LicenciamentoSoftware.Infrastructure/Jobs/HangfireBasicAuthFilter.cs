using Hangfire.Dashboard;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using System.Text;

namespace LicenciamentoSoftware.Infrastructure.Jobs;

/// <summary>
/// Filtro de autorização Basic Auth para o dashboard do Hangfire.
/// Comparação em tempo constante + bloqueio por IP após 5 falhas em 15 minutos
/// (ver <see cref="BasicAuthGuard"/> e <see cref="LoginAttemptTracker"/>).
/// </summary>
public sealed class HangfireBasicAuthFilter : IDashboardAuthorizationFilter
{
    private readonly string _user;
    private readonly string _password;
    private readonly LoginAttemptTracker _tracker;

    public HangfireBasicAuthFilter(string user, string password, LoginAttemptTracker tracker)
    {
        _user     = user;
        _password = password;
        _tracker  = tracker;
    }

    public bool Authorize(DashboardContext context)
    {
        var httpContext = context.GetHttpContext();

        // Bloqueio por IP de origem (o dashboard é exposto via Nginx/Cloudflare).
        var chave = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_tracker.IsLockedOut(chave))
        {
            Challenge(httpContext);
            return false;
        }

        var authHeader = httpContext.Request.Headers["Authorization"].FirstOrDefault();
        if (authHeader is null || !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            Challenge(httpContext);
            return false;
        }

        try
        {
            var encoded     = authHeader["Basic ".Length..].Trim();
            var decoded     = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var parts       = decoded.Split(':', 2);
            var user        = parts[0];
            var password    = parts.Length > 1 ? parts[1] : string.Empty;

            // Comparação em tempo constante (SHA-256 + FixedTimeEquals).
            if (BasicAuthGuard.AreEqual(user, _user) && BasicAuthGuard.AreEqual(password, _password))
            {
                _tracker.RegisterSuccess(chave);
                return true;
            }
        }
        catch
        {
            // credenciais mal formadas — nega
        }

        _tracker.RegisterFailure(chave);
        Challenge(httpContext);
        return false;
    }

    private static void Challenge(HttpContext ctx)
    {
        ctx.Response.StatusCode  = 401;
        ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"LicenseManager Jobs\"";
    }
}
