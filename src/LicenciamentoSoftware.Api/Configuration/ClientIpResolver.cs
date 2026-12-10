namespace LicenciamentoSoftware.Api.Configuration;

/// <summary>
/// Resolve o IP real do cliente para particionamento do rate limiting.
/// Mesma precedência já usada em ValidacaoController.ObterIpCliente:
/// Cloudflare (CF-Connecting-IP) → primeiro IP de X-Forwarded-For → RemoteIpAddress.
///
/// Limitação conhecida: o BFF (Web.Server) chama a API pela URL pública e não
/// repassa o IP do usuário final, então todo o tráfego do portal chega à API com
/// o IP de egresso da VM. Por isso os limites por IP dos endpoints de auth são
/// deliberadamente generosos (proteção contra flood) e a defesa real contra
/// brute force é o lockout por conta (ILoginAttemptTracker). Se o BFF passar a
/// repassar X-Forwarded-For, os limites por IP poderão ser apertados.
/// </summary>
internal static class ClientIpResolver
{
    internal static string ObterIp(HttpContext context)
    {
        // Cloudflare injeta o IP real do visitante neste header
        if (context.Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIp)
            && !string.IsNullOrWhiteSpace(cfIp))
            return cfIp.ToString().Trim();

        // Fallback: primeiro IP da cadeia X-Forwarded-For
        if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xffIp)
            && !string.IsNullOrWhiteSpace(xffIp))
            return xffIp.ToString().Split(',')[0].Trim();

        // Conexão direta (sem proxy)
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
