using System.Data;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Fila de conciliação manual e crédito do contrato
/// (Fase 4, tarefa 4.7, decisões G5/G6 e ponto A6).
/// Leitura sempre tenant-scoped pelo vendedor;
/// escrita sempre na transação de quem chama, para
/// resolução, baixa/estorno/crédito e trilha gravarem
/// juntos ou nada gravar. A trava da linha do item
/// serializa duas resoluções simultâneas do mesmo
/// fato — a segunda enxerga o item já resolvido e
/// não baixa de novo.
/// </summary>
public interface IFilaConciliacaoRepository
{
    /// <summary>
    /// Itens do vendedor por estado: "pendente" só os
    /// que esperam ação; "resolvida" os resolvidos e
    /// os estornos já revertidos automaticamente (G6,
    /// histórico); "todas" tudo. Mais antigos primeiro
    /// nos pendentes (quem espera há mais tempo na
    /// frente); histórico do mais recente ao mais
    /// antigo. AcoesPossiveis vem vazia daqui — quem
    /// decide as ações é o handler.
    /// </summary>
    Task<IReadOnlyList<ItemFilaConciliacaoResult>>
        ListarAsync(
            Guid idCliente, string estado,
            CancellationToken ct = default);

    /// <summary>Item do vendedor pelo id; de outro, null.</summary>
    Task<ItemFilaConciliacaoResult?> BuscarAsync(
        Guid idCliente, Guid itemId,
        CancellationToken ct = default);

    /// <summary>
    /// Trava a linha do item na transação e devolve o
    /// estado fresco dele (tenant-scoped).
    /// </summary>
    Task<ItemFilaConciliacaoResult?> TravarAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid itemId,
        CancellationToken ct = default);

    /// <summary>
    /// Marca o item como resolvido na transação, só se
    /// ele ainda estiver pendente — devolve false
    /// quando outra resolução chegou antes.
    /// </summary>
    Task<bool> MarcarResolvidoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid itemId, string resolucao, string motivo,
        Guid? resolvidoPor, Guid? tituloResolucaoId,
        Guid? baixaResolucaoId,
        CancellationToken ct = default);

    /// <summary>
    /// Registra o crédito do contrato (A6) na
    /// transação, ligado ao item que o originou — um
    /// crédito por item, garantido no banco.
    /// </summary>
    Task<Guid> InserirCreditoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid contratoId, Guid itemId,
        long valorCentavos, string? idTransacaoProvedor,
        Guid? criadoPor,
        CancellationToken ct = default);

    /// <summary>
    /// Créditos pendentes do contrato, do mais antigo
    /// ao mais novo, com as linhas travadas na
    /// transação — a geração do próximo título abate
    /// nesta ordem, sem duas gerações gastarem o
    /// mesmo crédito.
    /// </summary>
    Task<IReadOnlyList<CreditoContratoResult>>
        TravarCreditosPendentesAsync(
            IDbConnection connection,
            IDbTransaction transaction,
            Guid contratoId,
            CancellationToken ct = default);

    /// <summary>
    /// Registra quanto do crédito abateu o título que
    /// nasceu: aplicado por completo vira "aplicado";
    /// excedente continua "pendente" no mesmo contrato
    /// para o título seguinte (A6).
    /// </summary>
    Task RegistrarAplicacaoCreditoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid creditoId, long valorAplicadoCentavos,
        Guid tituloAplicadoId, Guid baixaAplicacaoId,
        CancellationToken ct = default);
}
