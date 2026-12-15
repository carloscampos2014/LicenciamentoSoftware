using System.Data;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Evento de webhook do provedor como ele é gravado
/// (Fase 4, tarefa 4.4, decisão G4): assinatura
/// válida ou não, dono identificado pela cobrança e
/// o detalhe consultado na API do provedor — valor,
/// estado e transação nunca vêm do corpo do
/// webhook. Nenhum corpo cru nem credencial entra
/// aqui. Resultado final é o que a conciliação da
/// tarefa 4.5 decidiu: baixa automática, fila,
/// reversão ou nada.
/// </summary>
public sealed record NovoEventoProvedor(
    Guid Id,
    string Provedor,
    string ChaveEvento,
    string? IdEventoProvedor,
    string? IdRecursoProvedor,
    string? Tipo,
    bool AssinaturaValida,
    Guid? IdCliente,
    Guid? CobrancaPixId,
    string? Ambiente,
    string? EstadoProvedor,
    long? ValorCobrancaProvedorCentavos,
    long? ValorPagoCentavos,
    string? IdTransacaoProvedor,
    string Resultado,
    string? Motivo);

/// <summary>
/// O que aconteceu ao gravar o evento: inserido
/// agora, reprocessado sobre uma tentativa anterior
/// cuja consulta ao provedor tinha falhado, ou
/// duplicado — o mesmo evento já tinha sido
/// processado e nada muda de novo.
/// </summary>
public enum InsercaoEventoProvedor
{
    Inserido,
    Reprocessado,
    Duplicado,
}

/// <summary>
/// Resultado da gravação do evento com o id da linha
/// que ficou no banco: no reprocessamento é o id da
/// tentativa anterior, não o id novo tentado — é ele
/// que a fila de conciliação referencia (tarefa 4.5).
/// </summary>
public sealed record ResultadoInsercaoEventoProvedor(
    InsercaoEventoProvedor Insercao,
    Guid EventoId);

/// <summary>
/// Eventos de webhook do provedor (Fase 4, tarefa
/// 4.4). O webhook não tem sessão de usuário: o dono
/// é identificado pela cobrança do id do recurso, e
/// a assinatura é validada com o segredo daquele
/// vendedor/ambiente (G4). A chave única do evento é
/// a trava contra duplicar — entregar o mesmo
/// evento N vezes grava uma vez e produz um efeito.
/// Escritas participam da unidade de trabalho para
/// evento + estado da cobrança + trilha gravarem
/// juntos.
/// </summary>
public interface IEventoProvedorRepository
{
    /// <summary>
    /// Cobranças com este id no provedor, de qualquer
    /// vendedor — é assim que o webhook sem sessão
    /// encontra o dono. Normalmente uma; se houver
    /// mais de uma, só a assinatura decide qual é a
    /// dona, e nenhuma informação vaza na resposta.
    /// </summary>
    Task<IReadOnlyList<LinhaCobrancaPix>>
        BuscarCobrancasPorIdProvedorAsync(
            string provedor, string idProvedor,
            CancellationToken ct = default);

    /// <summary>
    /// O evento desta chave já concluiu? Reentrega de
    /// evento concluído responde duplicado sem
    /// consultar o provedor de novo; tentativa cuja
    /// consulta falhou não conta — ela reprocessa.
    /// </summary>
    Task<bool> EventoJaProcessadoAsync(
        string chaveEvento,
        CancellationToken ct = default);

    /// <summary>
    /// Grava o evento na transação. Chave repetida de
    /// evento já processado devolve Duplicado sem
    /// tocar em nada; chave de tentativa cuja
    /// consulta ao provedor falhou é atualizada com o
    /// novo resultado (Reprocessado), para a
    /// reentrega do provedor conseguir concluir.
    /// </summary>
    Task<ResultadoInsercaoEventoProvedor> InserirEventoAsync(
        IDbConnection connection, IDbTransaction transaction,
        NovoEventoProvedor evento,
        CancellationToken ct = default);

    /// <summary>
    /// Fecha o resultado do evento na transação depois
    /// da conciliação decidir (tarefa 4.5): o evento
    /// grava primeiro para a fila poder referenciá-lo,
    /// a conciliação roda na mesma transação e o
    /// resultado final (baixa automática, fila,
    /// reversão) substitui o provisório antes do
    /// commit — fora da transação, ninguém vê o
    /// provisório.
    /// </summary>
    Task AtualizarResultadoEventoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid eventoId, string resultado, string? motivo,
        CancellationToken ct = default);

    /// <summary>
    /// Move a cobrança pendente para o estado que o
    /// provedor confirmou (paga, expirada ou
    /// cancelada), na transação. Cobrança já encerrada
    /// não regride nem avança por webhook fora de
    /// ordem: devolve false e o evento fica registrado
    /// para a conciliação (4.5/4.7) decidir.
    /// </summary>
    Task<bool> AtualizarEstadoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaPixId, string novoEstado,
        string? statusProvedor,
        string? detalheStatusProvedor,
        CancellationToken ct = default);

    /// <summary>
    /// Marca o último webhook válido recebido do
    /// vendedor (ambiguidade A4): é o que a tela
    /// Provedor Pix mostra para o erro de URL no
    /// painel do provedor aparecer.
    /// </summary>
    Task MarcarUltimoWebhookAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente,
        CancellationToken ct = default);
}
