using System.Security.Cryptography;
using System.Text;

namespace LicenciamentoSoftware.Application.Auth;

/// <summary>
/// Hash SHA-256 em hexadecimal minúsculo para tokens opacos persistidos
/// (refresh tokens). Mesmo padrão já usado por EsqueciSenhaHandler e
/// SolicitarReset2FAHandler para tokens de recuperação.
/// O valor bruto só existe na resposta ao cliente / cookie HttpOnly do BFF;
/// no banco fica apenas o hash, de forma que um vazamento do banco não
/// permite o uso dos refresh tokens.
/// </summary>
internal static class TokenHashHelper
{
    public static string Sha256Hex(string token) =>
        Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}
