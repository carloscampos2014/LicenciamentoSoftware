namespace LicenciamentoSoftware.Application.Abstractions;

/// <summary>
/// Rastreador de tentativas falhas de autenticação, usado para lockout progressivo
/// (achado 6 do pentest). A chave identifica o alvo da tentativa — e-mail normalizado
/// no login por senha, Id do usuário na verificação TOTP.
///
/// Implementação padrão é em memória (InMemoryLoginAttemptTracker, em
/// LicenciamentoSoftware.Application.Auth.Security): o estado se perde no
/// restart da API. Se o deploy passar a ter mais de uma réplica da API,
/// migrar para armazenamento compartilhado (tabela no PostgreSQL ou Redis).
/// </summary>
public interface ILoginAttemptTracker
{
    /// <summary>Indica se a chave está atualmente bloqueada.</summary>
    bool EstaBloqueado(string chave);

    /// <summary>Tempo restante de bloqueio, ou null se a chave não está bloqueada.</summary>
    TimeSpan? BloqueioRestante(string chave);

    /// <summary>Registra uma tentativa falha. Pode ativar (ou estender) o bloqueio.</summary>
    void RegistrarFalha(string chave);

    /// <summary>Registra sucesso e limpa o histórico da chave.</summary>
    void RegistrarSucesso(string chave);
}
