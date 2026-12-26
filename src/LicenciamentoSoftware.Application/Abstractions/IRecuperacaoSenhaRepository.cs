namespace LicenciamentoSoftware.Application.Abstractions;

/// <summary>
/// Porta de saída para persistência de tokens de recuperação de senha.
/// </summary>
public interface IRecuperacaoSenhaRepository
{
    /// <summary>Salva um novo token (como hash SHA-256) com expiração de 1 hora.</summary>
    Task SalvarAsync(Guid idUsuario, string tokenHash, DateTime expiraEm, CancellationToken ct = default);

    /// <summary>
    /// Busca um token válido (não expirado, não usado) pelo hash.
    /// Retorna null se não encontrado ou inválido.
    /// </summary>
    Task<TokenRecuperacao?> BuscarPorHashAsync(string tokenHash, CancellationToken ct = default);

    /// <summary>
    /// Reivindica o token de forma atômica: marca como usado apenas se ainda
    /// estiver pendente. Retorna true se este chamador reivindicou o token;
    /// false se ele já havia sido usado/invalidado (ex.: reuso concorrente
    /// do mesmo link). Deve rodar dentro da transação do handler.
    /// </summary>
    Task<bool> MarcarComoUsadoAsync(Guid idToken, CancellationToken ct = default);

    /// <summary>
    /// Invalida todos os tokens pendentes do usuário (links antigos deixam de
    /// valer). Deve rodar dentro da transação do handler.
    /// </summary>
    Task InvalidarPendentesAsync(Guid idUsuario, CancellationToken ct = default);

    /// <summary>
    /// Data/hora (UTC) do pedido de recuperação mais recente do usuário, ou
    /// null se nunca houve pedido. Usado para o cooldown por conta.
    /// </summary>
    Task<DateTime?> ObterUltimoPedidoAsync(Guid idUsuario, CancellationToken ct = default);
}

public sealed record TokenRecuperacao(Guid Id, Guid IdUsuario, DateTime ExpiraEm);
