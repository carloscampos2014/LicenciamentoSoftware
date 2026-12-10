using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;

namespace LicenciamentoSoftware.Admin;

/// <summary>
/// Handler de HTTP Basic Authentication para o painel Admin.
/// Credenciais configuradas via Admin:Usuario e Admin:Senha (appsettings ou env).
/// Comparação em tempo constante + bloqueio após 5 falhas em 15 minutos
/// (ver <see cref="BasicAuthGuard"/> e <see cref="LoginAttemptTracker"/>).
/// </summary>
public sealed class BasicAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private static readonly Action<ILogger, string, Exception?> LogBloqueioAdmin =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1, "AdminBasicAuthBloqueado"),
            "Basic Auth do Admin bloqueado por excesso de tentativas: {Usuario}");

    private readonly IConfiguration _config;
    private readonly LoginAttemptTracker _tracker;

    public BasicAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration config,
        LoginAttemptTracker tracker)
        : base(options, logger, encoder)
    {
        _config  = config;
        _tracker = tracker;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var authHeader))
            return Task.FromResult(AuthenticateResult.Fail("Authorization header ausente."));

        try
        {
            var header = AuthenticationHeaderValue.Parse(authHeader!);
            if (!string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.Fail("Scheme inválido."));

            var credenciais = Encoding.UTF8.GetString(
                Convert.FromBase64String(header.Parameter ?? string.Empty));

            var separador = credenciais.IndexOf(':', StringComparison.Ordinal);
            if (separador < 0)
                return Task.FromResult(AuthenticateResult.Fail("Credenciais malformadas."));

            var usuario = credenciais[..separador];
            var senha   = credenciais[(separador + 1)..];

            var usuarioEsperado = _config["Admin:Usuario"] ?? "admin";
            var senhaEsperada   = _config["Admin:Senha"]   ?? string.Empty;

            if (string.IsNullOrEmpty(senhaEsperada))
                return Task.FromResult(AuthenticateResult.Fail("Senha do Admin não configurada."));

            // Bloqueio por usuário após falhas repetidas (mitiga força bruta).
            if (_tracker.IsLockedOut(usuario))
            {
                LogBloqueioAdmin(Logger, usuario, null);
                return Task.FromResult(AuthenticateResult.Fail(
                    "Muitas tentativas de login. Tente novamente em 15 minutos."));
            }

            // Comparação em tempo constante (SHA-256 + FixedTimeEquals).
            if (!BasicAuthGuard.AreEqual(usuario, usuarioEsperado)
                || !BasicAuthGuard.AreEqual(senha, senhaEsperada))
            {
                _tracker.RegisterFailure(usuario);
                return Task.FromResult(AuthenticateResult.Fail("Credenciais inválidas."));
            }

            _tracker.RegisterSuccess(usuario);

            var claims    = new[] { new Claim(ClaimTypes.Name, usuario) };
            var identity  = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            var ticket    = new AuthenticationTicket(principal, Scheme.Name);

            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
        catch
        {
            return Task.FromResult(AuthenticateResult.Fail("Erro ao processar credenciais."));
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode  = 401;
        Response.Headers.WWWAuthenticate = "Basic realm=\"LicenciamentoSoftware Admin\"";
        return Task.CompletedTask;
    }
}
