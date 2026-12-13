using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Régua de inadimplência do contrato (tarefa 2.1, decisões
/// E1/E7): o estágio é calculado na leitura pela função pura
/// de domínio, dos títulos abertos com saldo e dos prazos
/// vigentes do contrato, com a data de referência em
/// America/Sao_Paulo. Nada de estágio gravado nem digitado —
/// mudar o prazo no contrato recalcula na consulta seguinte.
/// Com a flag desligada, módulo inativo sem vazar dado algum
/// (decisão D7). Leitor consulta.
/// </summary>
public sealed class ObterReguaContratoHandler
{
    private readonly IContratoRepository _repo;

    public ObterReguaContratoHandler(IContratoRepository repo) => _repo = repo;

    /// <param name="dataReferencia">
    /// Data do cálculo injetável para teste determinístico;
    /// nula usa o "hoje" em America/Sao_Paulo (decisão E7).
    /// </param>
    public async Task<ObterReguaResult> HandleAsync(
        Guid idCliente, Guid contratoId,
        DateTime? dataReferencia = null,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ObterReguaResult.ModuloInativo();

        var dados = await _repo.ObterDadosReguaAsync(
            idCliente, contratoId, ct);
        if (dados is null)
            return new ObterReguaResult.NaoEncontrado();

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        var calculado = ReguaInadimplencia.Calcular(
            dados.StatusContrato,
            dados.TitulosAbertos,
            new PrazosRegua(
                dados.DiasCarencia,
                dados.DiasAteRestrito,
                dados.DiasAteSuspensao,
                dados.PrazoXDias,
                dados.DiasAteCancelamento),
            referencia);

        // Encargos abertos do título que manda (tarefa 2.2,
        // decisão E3), recalculados na data de referência: a
        // régua mostra estágio e devido na mesma consulta.
        var composicao = new ComposicaoDevido(0, 0, 0, 0);
        var tituloQueManda = dados.TitulosAbertos.FirstOrDefault(
            t => t.Id == calculado.TituloQueMandaId);
        if (tituloQueManda is not null)
        {
            composicao = EncargosAtraso.Calcular(
                tituloQueManda.SaldoCentavos
                    + (dados.Lancamentos ?? [])
                        .Where(l => l.TituloId == tituloQueManda.Id)
                        .Sum(l => l.Lancamento.PrincipalCentavos),
                tituloQueManda.Vencimento,
                referencia,
                new ConfiguracaoEncargos(
                    dados.MultaPercentual,
                    dados.JurosMensalPercentual),
                (dados.Lancamentos ?? [])
                    .Where(l => l.TituloId == tituloQueManda.Id)
                    .Select(l => l.Lancamento)
                    .ToList());
        }

        return new ObterReguaResult.Sucesso(new ReguaContratoResult(
            contratoId,
            dados.StatusContrato,
            referencia,
            calculado.Estagio,
            calculado.StatusFinanceiro,
            calculado.DiasAtraso,
            calculado.TituloQueMandaId,
            calculado.VencimentoTituloQueManda,
            calculado.SaldoTituloQueMandaCentavos,
            calculado.ProximoMarcoEm,
            calculado.ProximoEstagio,
            dados.DiasCarencia,
            dados.DiasAteRestrito,
            dados.DiasAteSuspensao,
            dados.PrazoXDias,
            dados.DiasAteCancelamento,
            dados.ModoAplicacaoEstagios,
            dados.AdiarEfeitoFimSemana,
            composicao.MultaCentavos,
            composicao.JurosCentavos,
            composicao.TotalDevidoCentavos));
    }
}

public abstract record ObterReguaResult
{
    private ObterReguaResult() { }
    public sealed record Sucesso(ReguaContratoResult Regua)
        : ObterReguaResult;
    public sealed record NaoEncontrado : ObterReguaResult;
    public sealed record ModuloInativo : ObterReguaResult;
}
