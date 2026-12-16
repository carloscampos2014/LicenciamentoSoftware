using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Carteira vencida do vendedor (Fase 5, tarefa 5.2,
/// decisão H4): quanto está vencido e há quanto tempo,
/// nas faixas de 1 a 15, 16 a 30, 31 a 60 e mais de 60
/// dias de atraso, e a mesma carteira agrupada pelo
/// estágio calculado da régua de inadimplência. Cada
/// faixa e cada estágio listam os contratos que os
/// compõem, com saldo, dias de atraso e estágio — número
/// sem nome não serve para cobrar ninguém. O total das
/// faixas fecha com o total vencido do Resumo da Fase 1.
///
/// As faixas somam o SALDO de principal que falta, não o
/// valor de face do título: baixa parcial já abateu.
/// Título de R$ 300 vencido há 20 dias com baixa parcial
/// de R$ 100 entra na faixa 16 a 30 com R$ 200 (sem
/// encargos; com multa/juros, a baixa abate encargos
/// antes do principal, decisão E3, e o saldo é o
/// principal que resta). Multa e juros abertos vão
/// separados, como no Resumo da Fase 1: o total das
/// faixas é o total vencido do Resumo, calculado da
/// mesma fonte (títulos abertos vencidos com saldo,
/// composição de encargos da E3), e o total devido
/// (principal + encargos) também fecha com o dele.
///
/// Leituras de implementação: o dia do vencimento é o
/// dia 0 — título que vence hoje ainda não está vencido
/// e entra na faixa 1 a 15 amanhã; título renegociado
/// sai da carteira pelo acordo novo (o vencido antigo
/// não pesa depois da renegociação, os títulos do
/// acordo é que contam); contrato cancelado com saldo
/// em aberto continua aparecendo, marcado como
/// cancelado, porque é dinheiro que falta e o Resumo
/// também o conta. O agrupamento é pelo estágio
/// CALCULADO da régua (decisão E1); o estágio aplicado
/// (efeito que já vale, E2) e o selo de aguardando
/// confirmação vão em cada contrato, como na lista de
/// inadimplência. Contrato sem régua gravada não ganha
/// estágio inventado: cai no grupo "sem régua", sem
/// sumir do total. Com a flag desligada, módulo inativo
/// sem vazar dado (decisão D7). Leitor consulta.
/// </summary>
public sealed class ObterCarteiraVencidaHandler
{
    private static readonly DefinicaoFaixa[] Faixas =
    [
        new("1_15", "1 a 15 dias", 1, 15),
        new("16_30", "16 a 30 dias", 16, 30),
        new("31_60", "31 a 60 dias", 31, 60),
        new("mais_60", "Mais de 60 dias", 61, null),
    ];

    private readonly IContratoRepository _repo;

    public ObterCarteiraVencidaHandler(IContratoRepository repo)
        => _repo = repo;

    public async Task<ObterCarteiraVencidaResult> HandleAsync(
        Guid idCliente,
        DateTime? referencia = null,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ObterCarteiraVencidaResult.ModuloInativo();

        // "Hoje" em America/Sao_Paulo (decisão E7), como
        // na régua; a referência explícita existe para
        // teste determinístico e nunca vem da tela.
        var hoje = referencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);

        var dados = await _repo.ObterDadosCarteiraVencidaAsync(
            idCliente, hoje, ct);

        // Dia do vencimento é dia 0: só entra título com
        // pelo menos 1 dia de atraso e saldo em aberto.
        var titulos = dados.Titulos
            .Where(t => t.SaldoCentavos > 0
                        && DiasAtraso(t, hoje) >= 1)
            .ToList();

        // Estágio é do contrato (o título que manda é o
        // mais antigo em aberto com saldo, decisão E1):
        // calculado uma vez por contrato e repetido nas
        // faixas em que ele aparece.
        var estagioPorContrato = titulos
            .GroupBy(t => t.ContratoId)
            .ToDictionary(
                g => g.Key,
                g => CalcularEstagio(g.ToList(), hoje));

        var faixas = Faixas
            .Select(faixa => MontarFaixa(
                faixa, titulos, estagioPorContrato, hoje))
            .ToList();

        var estagios = MontarEstagios(
            titulos, estagioPorContrato, hoje);

        return new ObterCarteiraVencidaResult.Sucesso(
            new CarteiraVencidaResult(
                hoje,
                titulos.Sum(t => t.SaldoCentavos),
                titulos.Sum(t => t.MultaCentavos),
                titulos.Sum(t => t.JurosCentavos),
                titulos.Sum(t => t.TotalDevidoCentavos),
                titulos.Count,
                estagioPorContrato.Count,
                faixas,
                estagios));
    }

    private static FaixaCarteiraVencidaResult MontarFaixa(
        DefinicaoFaixa faixa,
        List<TituloVencidoCarteiraResult> titulos,
        Dictionary<Guid, EstagioContrato> estagioPorContrato,
        DateTime hoje)
    {
        var daFaixa = titulos
            .Where(t => NaFaixa(faixa, DiasAtraso(t, hoje)))
            .ToList();
        return new FaixaCarteiraVencidaResult(
            faixa.Codigo,
            faixa.Rotulo,
            faixa.DiasMinimo,
            faixa.DiasMaximo,
            daFaixa.Sum(t => t.SaldoCentavos),
            daFaixa.Sum(t => t.MultaCentavos),
            daFaixa.Sum(t => t.JurosCentavos),
            daFaixa.Sum(t => t.TotalDevidoCentavos),
            daFaixa.Count,
            ContratosDe(daFaixa, estagioPorContrato, hoje));
    }

    private static List<EstagioCarteiraVencidaResult>
        MontarEstagios(
            List<TituloVencidoCarteiraResult> titulos,
            Dictionary<Guid, EstagioContrato> estagioPorContrato,
            DateTime hoje)
    {
        // Estágios 1 a 5 sempre aparecem, mesmo zerados,
        // para o painel não mudar de forma conforme o
        // mês; estágio 0 (contrato encerrado com saldo) e
        // "sem régua" só aparecem quando existem, sem
        // sumir do total.
        var chaves = new List<int?> { 1, 2, 3, 4, 5 };
        if (estagioPorContrato.Values
                .Any(e => e.Calculado == 0))
            chaves.Insert(0, 0);
        if (estagioPorContrato.Values
                .Any(e => e.Calculado is null))
            chaves.Add(null);

        var resultado = new List<EstagioCarteiraVencidaResult>();
        foreach (var chave in chaves)
        {
            var doEstagio = titulos
                .Where(t => estagioPorContrato[t.ContratoId]
                                .Calculado == chave)
                .ToList();
            resultado.Add(new EstagioCarteiraVencidaResult(
                chave,
                chave is null
                    ? "sem_regua"
                    : ReguaInadimplencia.StatusDoEstagio(
                        chave.Value),
                RotuloEstagio(chave),
                doEstagio.Sum(t => t.SaldoCentavos),
                doEstagio.Sum(t => t.MultaCentavos),
                doEstagio.Sum(t => t.JurosCentavos),
                doEstagio.Sum(t => t.TotalDevidoCentavos),
                doEstagio.Count,
                ContratosDe(
                    doEstagio, estagioPorContrato, hoje)));
        }
        return resultado;
    }

    // Contrato pode aparecer em mais de uma faixa (título
    // em cada uma): o saldo listado é o daquela faixa, os
    // dias são os do título mais atrasado dela. No
    // agrupamento por estágio o contrato aparece uma vez,
    // com o saldo vencido inteiro.
    private static List<ContratoCarteiraVencidaResult>
        ContratosDe(
            List<TituloVencidoCarteiraResult> titulos,
            Dictionary<Guid, EstagioContrato> estagioPorContrato,
            DateTime hoje)
        => titulos
            .GroupBy(t => t.ContratoId)
            .Select(g =>
            {
                var primeiro = g.First();
                var estagio = estagioPorContrato[g.Key];
                return new ContratoCarteiraVencidaResult(
                    g.Key,
                    primeiro.ClienteNome,
                    primeiro.AplicativoTitulo,
                    primeiro.StatusContrato,
                    primeiro.StatusContrato == "cancelado",
                    g.Sum(t => t.SaldoCentavos),
                    g.Sum(t => t.MultaCentavos),
                    g.Sum(t => t.JurosCentavos),
                    g.Sum(t => t.TotalDevidoCentavos),
                    g.Max(t => DiasAtraso(t, hoje)),
                    g.Min(t => t.Vencimento.Date),
                    g.Count(),
                    estagio.Calculado,
                    estagio.StatusCalculado,
                    estagio.Aplicado,
                    estagio.StatusAplicado,
                    estagio.AguardandoConfirmacao);
            })
            .OrderByDescending(c => c.DiasAtraso)
            .ThenBy(c => c.ClienteNome, StringComparer.Ordinal)
            .ThenBy(c => c.ContratoId)
            .ToList();

    private static EstagioContrato CalcularEstagio(
        List<TituloVencidoCarteiraResult> titulosDoContrato,
        DateTime hoje)
    {
        var primeiro = titulosDoContrato[0];

        // Cancelado é o estágio 5 já aplicado, mesmo sem
        // régua gravada: o contrato continua na carteira
        // marcado como cancelado, com o saldo que falta.
        if (primeiro.StatusContrato == "cancelado")
            return new EstagioContrato(
                5, "cancelada", 5, "cancelada", false);

        // Sem régua gravada não há prazo para provar o
        // estágio: nunca inventar prazo (mesma leitura da
        // tarefa 5.1).
        if (primeiro.DiasCarencia is null
            || primeiro.DiasAteRestrito is null
            || primeiro.DiasAteSuspensao is null
            || primeiro.PrazoXDias is null
            || primeiro.DiasAteCancelamento is null)
            return new EstagioContrato(
                null, null, null, null, false);

        var prazos = new PrazosRegua(
            primeiro.DiasCarencia.Value,
            primeiro.DiasAteRestrito.Value,
            primeiro.DiasAteSuspensao.Value,
            primeiro.PrazoXDias.Value,
            primeiro.DiasAteCancelamento.Value);
        var abertos = titulosDoContrato
            .Select(t => new TituloAbertoRegua(
                t.TituloId, t.Numero, t.Vencimento,
                t.SaldoCentavos, "aberto"))
            .ToList();
        var calculado = ReguaInadimplencia.Calcular(
            primeiro.StatusContrato, abertos, prazos, hoje);
        var aplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos,
            primeiro.ModoAplicacaoEstagios,
            primeiro.EstagioConfirmado,
            primeiro.AdiarEfeitoFimSemana, hoje);
        return new EstagioContrato(
            calculado.Estagio,
            calculado.StatusFinanceiro,
            aplicado.Estagio,
            aplicado.StatusFinanceiro,
            aplicado.AguardandoConfirmacao);
    }

    private static int DiasAtraso(
        TituloVencidoCarteiraResult titulo, DateTime hoje)
        => (hoje - titulo.Vencimento.Date).Days;

    private static bool NaFaixa(
        DefinicaoFaixa faixa, int diasAtraso)
        => diasAtraso >= faixa.DiasMinimo
           && (faixa.DiasMaximo is null
               || diasAtraso <= faixa.DiasMaximo.Value);

    private static string RotuloEstagio(int? estagio)
        => estagio switch
        {
            0 => "Estágio 0 — a vencer",
            1 => "Estágio 1 — vencida",
            2 => "Estágio 2 — tolerância",
            3 => "Estágio 3 — restrita",
            4 => "Estágio 4 — suspensa",
            5 => "Estágio 5 — cancelada",
            _ => "Sem régua gravada",
        };

    private sealed record DefinicaoFaixa(
        string Codigo,
        string Rotulo,
        int DiasMinimo,
        int? DiasMaximo);

    private sealed record EstagioContrato(
        int? Calculado,
        string? StatusCalculado,
        int? Aplicado,
        string? StatusAplicado,
        bool AguardandoConfirmacao);
}

public abstract record ObterCarteiraVencidaResult
{
    private ObterCarteiraVencidaResult() { }
    public sealed record Sucesso(CarteiraVencidaResult Carteira)
        : ObterCarteiraVencidaResult;
    public sealed record ModuloInativo
        : ObterCarteiraVencidaResult;
}
