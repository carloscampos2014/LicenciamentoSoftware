using System.Data;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Item novo da fila de conciliação (Fase 4, tarefa
/// 4.5, decisões G5/G6): divergência que não baixou
/// sozinha ou estorno já revertido automaticamente,
/// com motivo, valores esperado/pago e a transação
/// do provedor. A tela e as ações de resolução são a
/// tarefa 4.7 — aqui só o registro, para o dinheiro
/// recebido nunca sumir sem aparecer para o vendedor.
/// </summary>
public sealed record NovoItemFilaConciliacao(
    Guid Id,
    Guid IdCliente,
    Guid CobrancaPixId,
    Guid ContratoId,
    Guid TituloId,
    Guid? EventoProvedorId,
    string Provedor,
    string Ambiente,
    string Motivo,
    string Estado,
    long? ValorEsperadoCentavos,
    long? ValorPagoCentavos,
    string? IdTransacaoProvedor,
    Guid? BaixaId);

/// <summary>
/// Persistência da conciliação Pix (Fase 4, tarefa
/// 4.5). Todas as escritas participam da transação
/// de quem chama — webhook hoje, conferência
/// periódica na 4.6 — para evento, baixa/estorno,
/// fila, estado da cobrança e trilha gravarem juntos
/// ou nada gravar.
/// </summary>
public interface IConciliacaoPixRepository
{
    /// <summary>
    /// Trava a linha da cobrança na transação e
    /// devolve o estado fresco dela: duas entregas
    /// simultâneas do mesmo pagamento conciliam uma
    /// de cada vez, e a segunda enxerga o efeito da
    /// primeira em vez de baixar de novo.
    /// </summary>
    Task<LinhaCobrancaPix?> TravarCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaPixId,
        CancellationToken ct = default);

    /// <summary>
    /// Baixa automática já gravada para esta transação
    /// do provedor neste título, ou nulo. É a
    /// conferência que faz repetir a conciliação ser
    /// no-op; o índice único (título, transação) da
    /// V012/V029 é a última trava no banco.
    /// </summary>
    Task<BaixaResult?> BuscarBaixaPorTransacaoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string idTransacaoProvedor,
        CancellationToken ct = default);

    /// <summary>
    /// Estorno já gravado desta baixa, ou nulo —
    /// estorno confirmado repetido não reverte duas
    /// vezes (G6).
    /// </summary>
    Task<BaixaResult?> BuscarEstornoDaBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid baixaId,
        CancellationToken ct = default);

    /// <summary>
    /// Grava o item da fila na transação. O mesmo fato
    /// (cobrança, motivo e transação) entra uma vez
    /// só: devolve false quando já existia, sem
    /// duplicar o item nem a trilha dele.
    /// </summary>
    Task<bool> InserirItemFilaAsync(
        IDbConnection connection, IDbTransaction transaction,
        NovoItemFilaConciliacao item,
        CancellationToken ct = default);

    /// <summary>
    /// Move a cobrança para o estado que a conciliação
    /// decidiu (paga, divergente ou estornada), só a
    /// partir dos estados de origem informados — evento
    /// fora de ordem não regride cobrança encerrada.
    /// Devolve false quando ela já não estava num dos
    /// estados de origem.
    /// </summary>
    Task<bool> AtualizarEstadoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaPixId, string novoEstado,
        IReadOnlyList<string> estadosOrigem,
        string? statusProvedor,
        string? detalheStatusProvedor,
        CancellationToken ct = default);
}
