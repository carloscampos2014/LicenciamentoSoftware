using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Receita prevista do vendedor (Fase 5, tarefa 5.1,
/// decisão H1): por mês, o previsto é a projeção das
/// renovações dos contratos ativos e pagantes
/// (quantidade x preço x periodicidade, já com o
/// desconto do contrato, nas datas de renovação a
/// partir do início) e o já faturado é a soma dos
/// títulos reais com vencimento no mês — duas colunas
/// separadas, sem misturar. Horizonte de 12 meses a
/// partir do mês corrente (leitura A1). Quem projeta
/// (leitura A2): só contrato ativo e pagante —
/// em teste declarado, suspenso (estágio 4 aplicado)
/// ou cancelado fica fora; restrito (estágio 3)
/// continua projetando, porque ainda é cliente
/// pagante em atraso. Crédito pendente aparece
/// separado, fora do previsto (leitura A3). Com a
/// flag desligada, módulo inativo sem vazar dado
/// (decisão D7). Leitor consulta.
/// </summary>
public sealed class ObterReceitaPrevistaHandler
{
    private const int MesesHorizonte = 12;

    private static readonly string[] OrdemPeriodicidades =
    [
        "mensal", "trimestral", "quadrimestral",
        "semestral", "anual", "compra_unica",
    ];

    private readonly IContratoRepository _repo;

    public ObterReceitaPrevistaHandler(IContratoRepository repo)
        => _repo = repo;

    public async Task<ObterReceitaPrevistaResult> HandleAsync(
        Guid idCliente,
        DateTime? referencia = null,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ObterReceitaPrevistaResult.ModuloInativo();

        // "Hoje" em America/Sao_Paulo (decisão E7), como
        // na régua; a referência explícita existe para
        // teste determinístico e nunca vem da tela.
        var hoje = referencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        var inicio = new DateTime(hoje.Year, hoje.Month, 1);
        var fimExclusivo = inicio.AddMonths(MesesHorizonte);

        var dados = await _repo.ObterDadosReceitaPrevistaAsync(
            idCliente, hoje, inicio, fimExclusivo, ct);

        var quebras = new Dictionary<
            (int Mes, string Periodicidade, string TipoContagem),
            AcumuladorQuebra>();

        foreach (var contrato in dados.Contratos)
        {
            if (!Projeta(contrato, hoje))
                continue;

            var meses = CalculoFinanceiro.MesesPorPeriodicidade(
                contrato.Periodicidade);
            var periodoInicio = contrato.DataInicio.Date;
            // Primeira renovação dentro do horizonte: os
            // períodos andam em ciclos da periodicidade a
            // partir do início do contrato, igual à
            // geração do próximo título (tarefa 1.3). O
            // mês da renovação é o mês do vencimento
            // projetado, o mesmo critério do faturado.
            while (periodoInicio < inicio)
                periodoInicio = periodoInicio.AddMonths(meses);

            while (periodoInicio < fimExclusivo)
            {
                var indice = IndiceMes(inicio, periodoInicio);
                var acumulador = ObterAcumulador(
                    quebras, indice,
                    contrato.Periodicidade!, contrato.TipoContagem);
                acumulador.PrevistoCentavos
                    += contrato.ValorPeriodoCentavos;
                acumulador.QuantidadeRenovacoes++;
                periodoInicio = periodoInicio.AddMonths(meses);
            }
        }

        foreach (var titulo in dados.TitulosFaturados)
        {
            var indice = IndiceMes(inicio, titulo.Vencimento.Date);
            if (indice < 0 || indice >= MesesHorizonte)
                continue;
            var acumulador = ObterAcumulador(
                quebras, indice,
                titulo.Periodicidade, titulo.TipoContagem);
            acumulador.FaturadoCentavos += titulo.ValorCentavos;
            acumulador.QuantidadeTitulosFaturados++;
        }

        var mesesPainel = new List<MesReceitaPrevistaResult>();
        for (var indice = 0; indice < MesesHorizonte; indice++)
        {
            var quebrasMes = quebras
                .Where(q => q.Key.Mes == indice)
                .Select(q => new QuebraReceitaResult(
                    q.Key.Periodicidade,
                    q.Key.TipoContagem,
                    q.Value.PrevistoCentavos,
                    q.Value.FaturadoCentavos,
                    q.Value.QuantidadeRenovacoes,
                    q.Value.QuantidadeTitulosFaturados))
                .OrderBy(q => PosicaoPeriodicidade(q.Periodicidade))
                .ThenBy(q => q.TipoContagem, StringComparer.Ordinal)
                .ToList();
            mesesPainel.Add(new MesReceitaPrevistaResult(
                inicio.AddMonths(indice),
                quebrasMes.Sum(q => q.PrevistoCentavos),
                quebrasMes.Sum(q => q.FaturadoCentavos),
                quebrasMes));
        }

        return new ObterReceitaPrevistaResult.Sucesso(
            new ReceitaPrevistaResult(
                hoje, mesesPainel, dados.CreditoPendenteCentavos));
    }

    // Leitura A2: projeta só contrato ativo e pagante.
    // Cancelado/encerrado não projeta; em teste
    // declarado (referência antes do fim do teste)
    // não projeta; suspenso é o estágio 4 APLICADO —
    // o efeito que já vale na licença (E1/E2): no modo
    // manual, estágio duro calculado aguardando
    // confirmação ainda não suspendeu ninguém, e o
    // restrito (3) projeta. Sem régua gravada não dá
    // para provar o estágio: não projeta.
    private static bool Projeta(
        DadosContratoReceitaResult contrato, DateTime hoje)
    {
        if (contrato.Status != "ativo"
            || contrato.Periodicidade is null)
            return false;
        if (hoje < contrato.DataInicio.Date
                .AddDays(contrato.PeriodoTesteDias))
            return false;
        if (contrato.DiasCarencia is null
            || contrato.DiasAteRestrito is null
            || contrato.DiasAteSuspensao is null
            || contrato.PrazoXDias is null
            || contrato.DiasAteCancelamento is null)
            return false;

        var prazos = new PrazosRegua(
            contrato.DiasCarencia.Value,
            contrato.DiasAteRestrito.Value,
            contrato.DiasAteSuspensao.Value,
            contrato.PrazoXDias.Value,
            contrato.DiasAteCancelamento.Value);
        var calculado = ReguaInadimplencia.Calcular(
            contrato.Status, contrato.TitulosAbertos,
            prazos, hoje);
        var aplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, contrato.ModoAplicacaoEstagios,
            contrato.EstagioConfirmado,
            contrato.AdiarEfeitoFimSemana, hoje);
        return aplicado.Estagio <= 3;
    }

    private static int IndiceMes(DateTime inicio, DateTime data)
        => (data.Year - inicio.Year) * 12 + data.Month - inicio.Month;

    private static int PosicaoPeriodicidade(string periodicidade)
    {
        var posicao = Array.IndexOf(
            OrdemPeriodicidades, periodicidade);
        return posicao < 0 ? OrdemPeriodicidades.Length : posicao;
    }

    private static AcumuladorQuebra ObterAcumulador(
        Dictionary<
            (int Mes, string Periodicidade, string TipoContagem),
            AcumuladorQuebra> quebras,
        int mes, string periodicidade, string tipoContagem)
    {
        var chave = (mes, periodicidade, tipoContagem);
        if (!quebras.TryGetValue(chave, out var acumulador))
        {
            acumulador = new AcumuladorQuebra();
            quebras[chave] = acumulador;
        }
        return acumulador;
    }

    private sealed class AcumuladorQuebra
    {
        public long PrevistoCentavos { get; set; }
        public long FaturadoCentavos { get; set; }
        public int QuantidadeRenovacoes { get; set; }
        public int QuantidadeTitulosFaturados { get; set; }
    }
}

public abstract record ObterReceitaPrevistaResult
{
    private ObterReceitaPrevistaResult() { }
    public sealed record Sucesso(ReceitaPrevistaResult Receita)
        : ObterReceitaPrevistaResult;
    public sealed record ModuloInativo : ObterReceitaPrevistaResult;
}
