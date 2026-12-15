using System.Data;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Linha da cobrança Pix como está no banco (Fase 4,
/// tarefa 4.3, decisões G1/G2/G7): uma por título e
/// por fatura, referência própria, valor e composição
/// fotografados, copia-e-cola do provedor, validade
/// até o vencimento, estado e ambiente. CopiaECola
/// nulo com estado pendente = criação ainda não
/// concluída, aguardando nova tentativa (G2) — a
/// última falha fica em UltimoErroMensagem, visível
/// na tela da fatura, sem credencial em lugar nenhum.
/// </summary>
public sealed record LinhaCobrancaPix(
    Guid Id,
    Guid IdCliente,
    Guid ContratoId,
    Guid TituloId,
    Guid FaturaId,
    string Ambiente,
    string Referencia,
    string Txid,
    string? IdProvedor,
    long ValorCentavos,
    long ValorPrincipalCentavos,
    long ValorMultaCentavos,
    long ValorJurosCentavos,
    string? CopiaECola,
    DateTime ValidadeAte,
    string Estado,
    string? StatusProvedor,
    int Tentativas,
    string? UltimoErroTipo,
    string? UltimoErroMensagem,
    DateTime CriadoEm,
    DateTime AtualizadoEm);

/// <summary>
/// Fatura candidata à criação/sincronização da
/// cobrança Pix no job diário (G2): vendedor com o
/// módulo ligado e credencial no ambiente ativo,
/// título aberto ainda não vencido sem cobrança
/// concluída — ou cobrança pendente de título que já
/// venceu/fechou, para expirar/cancelar (G1). O
/// cursor é o id da fatura, em ordem, sem carregar a
/// carteira inteira (VM de 951 MB).
/// </summary>
public sealed record CandidataCobrancaPix(
    Guid IdCliente,
    Guid FaturaId);

/// <summary>
/// Cobranças Pix do vendedor (Fase 4, tarefa 4.3).
/// Toda leitura filtra pelo vendedor — cobrança de
/// um nunca aparece nem é usada para outro.
/// Escritas participam da unidade de trabalho para
/// cobrança + trilha gravarem juntas; a chamada ao
/// provedor acontece fora da transação, entre a
/// linha pendente e a conclusão dela (G2).
/// </summary>
public interface ICobrancaPixRepository
{
    /// <summary>
    /// Cobrança da fatura do vendedor, ou nulo quando
    /// ainda não há linha (sem credencial ativa, nada
    /// é tentado e nenhuma linha nasce — G2).
    /// </summary>
    Task<LinhaCobrancaPix?> BuscarPorFaturaAsync(
        Guid idCliente, Guid faturaId,
        CancellationToken ct = default);

    /// <summary>
    /// Cobrança do título do vendedor, ou nulo quando
    /// ainda não há linha.
    /// </summary>
    Task<LinhaCobrancaPix?> BuscarPorTituloAsync(
        Guid idCliente, Guid tituloId,
        CancellationToken ct = default);

    /// <summary>
    /// Grava a linha pendente da cobrança antes da
    /// chamada ao provedor, na transação. Idempotente:
    /// título que já tem cobrança devolve a existente
    /// sem duplicar nem sobrescrever a fotografia —
    /// rodar a criação duas vezes é no-op (G2).
    /// </summary>
    Task<LinhaCobrancaPix> InserirPendenteAsync(
        IDbConnection connection, IDbTransaction transaction,
        LinhaCobrancaPix nova,
        CancellationToken ct = default);

    /// <summary>
    /// Atualiza valor/composição/ambiente/validade da
    /// linha ainda pendente sem id do provedor — ex.:
    /// baixa parcial entre a falha e a nova tentativa
    /// muda o saldo que o QR deve cobrar. Linha já
    /// concluída ou encerrada não muda: a fotografia
    /// da cobrança criada é imutável.
    /// </summary>
    Task<bool> AtualizarPendenteAsync(
        IDbConnection connection, IDbTransaction transaction,
        LinhaCobrancaPix atualizada,
        CancellationToken ct = default);

    /// <summary>
    /// Conclui a criação com o que o provedor devolveu
    /// (id, copia-e-cola, status), na transação, só se
    /// a linha ainda está pendente sem id do provedor.
    /// Devolve false quando outra rodada já concluiu —
    /// a chave de idempotência garante que é a mesma
    /// cobrança no provedor.
    /// </summary>
    Task<bool> ConcluirCriacaoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaId, string idProvedor,
        string? copiaECola, string? statusProvedor,
        string? detalheStatusProvedor,
        CancellationToken ct = default);

    /// <summary>
    /// Registra a falha da tentativa (criação ou
    /// cancelamento) na linha e soma a tentativa, na
    /// transação — a falha fica visível na tela e o
    /// job tenta de novo enquanto o título não venceu
    /// (G2). Nunca grava credencial.
    /// </summary>
    Task RegistrarFalhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaId, string erroTipo, string erroMensagem,
        CancellationToken ct = default);

    /// <summary>
    /// Encerra a cobrança pendente como cancelada ou
    /// expirada (título pago/cancelado/renegociado ou
    /// vencido — G1), na transação. Devolve false
    /// quando ela já não estava pendente: encerrar de
    /// novo é no-op, sem trilha duplicada.
    /// </summary>
    Task<bool> EncerrarAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaId, string estadoFinal,
        string? statusProvedor,
        CancellationToken ct = default);

    /// <summary>
    /// Lote de faturas candidatas ao job diário depois
    /// do cursor: criar a cobrança que falta (título
    /// aberto, não vencido, com credencial ativa) e
    /// sincronizar a pendente cujo título venceu ou
    /// fechou. Ordem de id da fatura.
    /// </summary>
    Task<IReadOnlyList<CandidataCobrancaPix>>
        ListarCandidatasAsync(
            DateTime dataReferencia, Guid? depoisDeFaturaId,
            int tamanhoLote,
            CancellationToken ct = default);

    /// <summary>
    /// Lote de cobranças candidatas à conferência
    /// periódica (tarefa 4.6, decisão G4) depois do
    /// cursor: com id no provedor e dentro das
    /// janelas recentes — pendente/expirada/cancelada
    /// com validade de até 30 dias atrás (pagamento
    /// sem webhook; expirada/cancelada só enquanto o
    /// fato ainda não está na fila) e paga/divergente
    /// atualizada há até 90 dias (detecção de
    /// estorno, G6). Ordem de id da cobrança, sem
    /// carregar a carteira inteira (VM de 951 MB).
    /// Módulo desligado entra: o registro nunca é
    /// bloqueado e o efeito espera na fila (4.5).
    /// </summary>
    Task<IReadOnlyList<LinhaCobrancaPix>>
        ListarParaConferenciaAsync(
            DateTime dataReferencia,
            Guid? depoisDeCobrancaId,
            int tamanhoLote,
            CancellationToken ct = default);
}
