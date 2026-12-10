namespace LicenciamentoSoftware.Application.Abstractions;

public record TokenPar(string AccessToken, string RefreshToken, DateTime AccessTokenExpiracao);

/// <summary>
/// Porta para geração e validação de tokens JWT.
/// </summary>
public interface IJwtTokenService
{
    TokenPar GerarTokenPar(Guid idUsuario, Guid idCliente, string nome, string papel, string? email = null);

    /// <summary>
    /// Gera um token temporário (ex.: "Desafio2FA", "DefinirSenha") com expiração
    /// própria — curto (5 min), sem valor de sessão. Os papéis temporários são
    /// rejeitados pelas policies de autorização (ver ServiceCollectionExtensions).
    /// </summary>
    TokenPar GerarTokenTemporario(Guid idUsuario, Guid idCliente, string nome, string papel, TimeSpan expiracao, string? email = null);
    string GerarRefreshToken();
    bool ValidarAccessToken(string token, out Guid idUsuario);

    /// <summary>
    /// Valida o token e retorna os claims. Retorna null se inválido ou expirado.
    /// Usado para validar tokens temporários (ex: "DefinirSenha").
    /// </summary>
    System.Security.Claims.ClaimsPrincipal? ValidarToken(string token);
}
