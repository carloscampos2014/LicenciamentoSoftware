namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Porta para proteger a credencial do provedor Pix
/// persistida (Fase 4, tarefa 4.2, decisão G3):
/// Access Token e segredo do webhook criptografados
/// em repouso, com finalidade própria, mesmo padrão
/// do segredo TOTP. Descriptografia só em memória, no
/// momento da chamada ao provedor ou da validação da
/// assinatura — nunca em tela, log, trilha ou
/// resposta de API.
/// </summary>
public interface IProtetorCredencialProvedor
{
    /// <summary>Cifra o valor em claro para persistência.</summary>
    string Proteger(string valor);

    /// <summary>
    /// Recupera o valor em claro. Lança
    /// <see cref="System.Security.Cryptography.CryptographicException"/>
    /// se o valor não for um protegido válido (ex.:
    /// chave de proteção perdida) — o chamador pede
    /// para o vendedor recadastrar a credencial.
    /// </summary>
    string Desproteger(string valorProtegido);
}
