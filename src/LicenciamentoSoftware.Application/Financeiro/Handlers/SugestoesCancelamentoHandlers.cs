using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Sugestões de cancelamento do vendedor (Fase 5,
/// tarefa 5.5, decisão H5): contrato cujo título aberto
/// mais antigo com saldo cruzou o prazo de cancelamento
/// gravado no contrato (padrão de 90 dias de atraso,
/// decisão E5 da Fase 2) aparece aqui como sugestão —
/// e só como sugestão. Nenhum job cancela contrato: os
/// estágios 3 e 4 são automáticos para todos desde a
/// tarefa 5.4 (H2), mas o cancelamento (5) continua
/// sempre na mão humana, com clique e motivo do
/// vendedor pelo caminho de confirmação já existente
/// (ConfirmarEstagioHandler, tarefa 2.6 — devolução
/// proporcional registrada e paga fora da plataforma,
/// sem reativação). Enquanto o vendedor não decide, o
/// contrato continua suspenso (estágio 4 aplicado, no
/// máximo) e sugerido; se o cliente quitar ou
/// renegociar, ele sai da lista na leitura seguinte,
/// porque sugestão é leitura calculada da régua
/// (decisão E1), não registro gravado que expira ou
/// some sozinho.
///
/// Leituras de implementação: o prazo conta do
/// vencimento mais antigo com saldo (o título que
/// manda na régua), e a borda é a da régua desde a
/// Fase 2 — aos 90 dias de atraso o estágio calculado
/// já é 5 e o contrato já é sugerido; com 89, ainda
/// não. O saldo mostrado é o total: principal vencido
/// que falta, multa/juros abertos separados e todo o
/// principal em aberto do contrato, incluindo título
/// ainda a vencer. Contrato já cancelado ou encerrado
/// não é sugestão (cancelado já foi decidido; a dívida
/// dele continua na carteira vencida e na
/// inadimplência). Com a flag desligada, módulo
/// inativo sem vazar dado algum (decisão D7). Leitor
/// consulta; cancelar continua sendo do
/// AdministradorCliente, como na Fase 2. Só lado do
/// vendedor: admin da plataforma intocado.
/// </summary>
public sealed class ListarSugestoesCancelamentoHandler
{
    private readonly IContratoRepository _repo;

    public ListarSugestoesCancelamentoHandler(
        IContratoRepository repo) => _repo = repo;

    /// <param name="dataReferencia">
    /// Data do cálculo injetável para teste
    /// determinístico; nula usa o "hoje" em
    /// America/Sao_Paulo (decisão E7).
    /// </param>
    public async Task<ListarSugestoesCancelamentoResult>
        HandleAsync(
            Guid idCliente,
            DateTime? dataReferencia = null,
            CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarSugestoesCancelamentoResult
                .ModuloInativo();

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(
                DateTimeOffset.UtcNow);
        var contratos = await _repo.ListarDadosReguaContratosAsync(
            idCliente, ct);
        var itens = contratos
            .Select(dados => MontarSugestao(dados, referencia))
            .OfType<SugestaoCancelamentoResult>()
            .OrderByDescending(item => item.DiasAtraso)
            .ThenBy(
                item => item.ClienteNome, StringComparer.Ordinal)
            .ToList();
        return new ListarSugestoesCancelamentoResult
            .Sucesso(itens);
    }

    private static SugestaoCancelamentoResult? MontarSugestao(
        DadosReguaContratoResult dados, DateTime referencia)
    {
        // Já decidido não volta como sugestão: cancelado
        // é o estágio 5 aplicado pelo clique do vendedor
        // (sem reativação) e encerrado está fora da régua.
        if (dados.StatusContrato is "cancelado" or "encerrado")
            return null;

        var item = ReguaMontagem.MontarItem(dados, referencia);
        if (item.EstagioCalculado < 5
            || item.VencimentoTituloQueManda is not { } vencimento)
        {
            return null;
        }

        // Saldo total em aberto: todo título aberto com
        // saldo, vencido ou ainda a vencer. O vencido
        // com encargos vem da montagem da inadimplência
        // (mesma conta, decisão E3); título a vencer não
        // tem encargo, só principal.
        var saldoTotalAberto = dados.TitulosAbertos
            .Where(t => t.Status == "aberto"
                        && t.SaldoCentavos > 0)
            .Sum(t => t.SaldoCentavos);
        var quantidadeAbertos = dados.TitulosAbertos.Count(
            t => t.Status == "aberto" && t.SaldoCentavos > 0);

        return new SugestaoCancelamentoResult(
            dados.ContratoId,
            item.ClienteNome,
            item.AplicativoTitulo,
            dados.StatusContrato,
            item.DiasAtraso,
            dados.DiasAteCancelamento,
            vencimento,
            vencimento.Date.AddDays(dados.DiasAteCancelamento),
            item.EstagioCalculado,
            item.StatusFinanceiroCalculado,
            item.EstagioAplicado,
            item.StatusFinanceiroAplicado,
            item.AguardandoConfirmacao,
            item.SaldoPrincipalCentavos,
            item.MultaCentavos,
            item.JurosCentavos,
            item.TotalDevidoCentavos,
            saldoTotalAberto,
            saldoTotalAberto + item.MultaCentavos
                + item.JurosCentavos,
            quantidadeAbertos);
    }
}

public abstract record ListarSugestoesCancelamentoResult
{
    private ListarSugestoesCancelamentoResult() { }
    public sealed record Sucesso(
        IReadOnlyList<SugestaoCancelamentoResult> Itens)
        : ListarSugestoesCancelamentoResult;
    public sealed record ModuloInativo
        : ListarSugestoesCancelamentoResult;
}
