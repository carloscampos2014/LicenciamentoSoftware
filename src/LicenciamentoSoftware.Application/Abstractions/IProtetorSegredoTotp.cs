namespace LicenciamentoSoftware.Application.Abstractions;

/// <summary>
/// Porta para proteger o segredo TOTP persistido (colunas totp_secret_hash e
/// totp_secret_pendente — o nome das colunas é histórico; o valor guardado é
/// o segredo <b>protegido</b>, não um hash).
/// Implementação: ASP.NET Core Data Protection (TotpSecretProtector).
/// </summary>
public interface IProtetorSegredoTotp
{
    /// <summary>Cifra o segredo em claro para persistência.</summary>
    string Proteger(string segredo);

    /// <summary>
    /// Recupera o segredo em claro a partir do valor persistido.
    /// Retorna <c>EraLegado = true</c> quando o valor é um segredo legado em
    /// texto claro (Base32 de 20 bytes, formato de TotpService.GerarSegredo);
    /// o chamador deve reescrevê-lo protegido no primeiro uso bem-sucedido
    /// (upgrade preguiçoso — o 2FA nunca é invalidado pela migração).
    /// Lança <see cref="System.Security.Cryptography.CryptographicException"/>
    /// se o valor não for nem protegido válido nem legado plausível.
    /// </summary>
    (string Segredo, bool EraLegado) Desproteger(string valor);
}
