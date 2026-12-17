using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Taxa de recuperação e renovações do vendedor
/// (Fase 5, tarefa 5.3, decisões H3 e H6): a taxa mede
/// se a régua de cobrança funciona — dos títulos que
/// VENCERAM em cada mês (a coorte é a dos vencidos do
/// período, não a das baixas recentes; a leitura da
/// issue #305 foi substituída pela H3), quanto foi
/// resolvido em até 30 dias depois de cada vencimento,
/// por valor e por quantidade, os dois visíveis.
/// Resolvido é título baixado por inteiro (saldo de
/// principal zerado pelas baixas) ou renegociado
/// dentro da janela; resolução no dia 31 não conta e
/// baixa parcial não é resolução — o parcial já
/// aparece na carteira vencida da 5.2 pelo saldo. Ao
/// lado, os contratos que renovam nos próximos 60
/// dias, ordenados por data, com os anuais em
/// destaque (H6): anual é dinheiro grande e decisão
/// do cliente, o vendedor precisa de tempo para
/// conversar antes da véspera.
///
/// Leituras de implementação: a coorte fecha por mês
/// de vencimento, últimos 6 meses incluindo o
/// corrente, mês mais recente primeiro; mês cuja
/// janela de 30 dias do último dia ainda não fechou
/// aparece "em apuração" com os números marcados
/// (leitura A4), para a taxa não nascer baixa e subir
/// depois parecendo pior do que é. Título que ainda
/// não venceu não entra na coorte do mês corrente, e
/// título cancelado fica fora — cancelado não é
/// cobrança que a régua recupera. O valor da coorte é
/// o valor de face do título (principal); multa e
/// juros não entram nem no denominador nem no
/// numerador. A data da resolução é a data em que o
/// saldo de principal zerou (estorno que reabre
/// desfaz a resolução até quitar de novo) ou a data
/// em que o acordo da renegociação nasceu. Título do
/// acordo entra na coorte do vencimento dele, como
/// qualquer título: o original conta resolvido no mês
/// dele, o acordo cobra no mês dele. Mês sem título
/// vencido não tem taxa (nula, não zero).
///
/// Renovação é a próxima virada de ciclo do contrato
/// de assinatura a partir do início, a mesma conta da
/// projeção da receita prevista (5.1); janela
/// inclusiva — renovação daqui a exatos 60 dias
/// entra, 61 fica fora. Contrato cancelado ou
/// encerrado não renova e não aparece; suspenso
/// (estágio 4 aplicado da régua, o efeito que já vale
/// na licença) aparece marcado, porque ainda é
/// contrato vivo. Contrato sem régua gravada aparece
/// sem marca de suspenso: sem prazo gravado não se
/// prova estágio, nunca se inventa. Compra única não
/// renova. Com a flag desligada, módulo inativo sem
/// vazar dado (decisão D7). Leitor consulta; admin da
/// plataforma intocado.
/// </summary>
public sealed class ObterTaxaRecuperacaoHandler
{
    private const int MesesCoorte = 6;
    private const int DiasJanelaResolucao = 30;
    private const int DiasJanelaRenovacao = 60;

    private readonly IContratoRepository _repo;

    public ObterTaxaRecuperacaoHandler(IContratoRepository repo)
        => _repo = repo;

    public async Task<ObterTaxaRecuperacaoResult> HandleAsync(
        Guid idCliente,
        DateTime? referencia = null,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ObterTaxaRecuperacaoResult.ModuloInativo();

        // "Hoje" em America/Sao_Paulo (decisão E7), como
        // na régua; a referência explícita existe para
        // teste determinístico e nunca vem da tela.
        var hoje = referencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        var mesCorrente = new DateTime(hoje.Year, hoje.Month, 1);
        var inicioCoorte = mesCorrente.AddMonths(-(MesesCoorte - 1));
        var fimCoorteExclusivo = mesCorrente.AddMonths(1);

        var dados = await _repo.ObterDadosTaxaRecuperacaoAsync(
            idCliente, hoje, inicioCoorte, fimCoorteExclusivo, ct);

        var meses = new List<MesTaxaRecuperacaoResult>();
        for (var indice = MesesCoorte - 1; indice >= 0; indice--)
        {
            var mes = inicioCoorte.AddMonths(indice);
            meses.Add(MontarMes(mes, dados.Titulos, hoje));
        }

        var renovacoes = MontarRenovacoes(dados.Contratos, hoje);

        return new ObterTaxaRecuperacaoResult.Sucesso(
            new TaxaRecuperacaoResult(
                hoje,
                meses,
                renovacoes,
                renovacoes.Count,
                renovacoes.Sum(r => r.ValorPeriodoCentavos)));
    }

    private static MesTaxaRecuperacaoResult MontarMes(
        DateTime mes,
        IReadOnlyList<TituloCoorteTaxaResult> titulos,
        DateTime hoje)
    {
        var daCoorte = titulos
            .Where(t => t.Status != "cancelado"
                        && t.Vencimento.Date >= mes
                        && t.Vencimento.Date < mes.AddMonths(1)
                        && t.Vencimento.Date <= hoje)
            .ToList();
        var resolvidos = daCoorte.Where(ResolvidoNaJanela).ToList();

        var valorVencido = daCoorte.Sum(t => t.ValorCentavos);
        var valorResolvido = resolvidos.Sum(t => t.ValorCentavos);

        // Em apuração (A4): a janela de 30 dias do
        // último dia do mês ainda não fechou — título
        // vencido no fim do mês ainda pode resolver
        // dentro da janela e mudar a taxa.
        var ultimoDia = mes.AddMonths(1).AddDays(-1);
        var emApuracao =
            hoje <= ultimoDia.AddDays(DiasJanelaResolucao);

        return new MesTaxaRecuperacaoResult(
            mes,
            emApuracao,
            valorVencido,
            valorResolvido,
            daCoorte.Count,
            resolvidos.Count,
            Taxa(valorResolvido, valorVencido),
            Taxa(resolvidos.Count, daCoorte.Count));
    }

    // Resolvido em até 30 dias do vencimento (H3):
    // renegociado conta pela data em que o acordo
    // nasceu; baixado conta pela data em que o saldo
    // de principal zerou. Parcial não resolve, dia 31
    // não conta, e pagamento antes do vencimento conta
    // (resolveu no prazo).
    private static bool ResolvidoNaJanela(
        TituloCoorteTaxaResult titulo)
    {
        var dataResolucao = DataResolucao(titulo);
        return dataResolucao is not null
               && (dataResolucao.Value.Date
                   - titulo.Vencimento.Date).Days
                   <= DiasJanelaResolucao;
    }

    private static DateTime? DataResolucao(
        TituloCoorteTaxaResult titulo)
    {
        if (titulo.Status == "renegociado")
            return titulo.DataRenegociacao;

        // Principal abatido líquido em ordem de data
        // (estorno entra negativo e reabre): a resolução
        // é a última vez em que o acumulado alcançou o
        // valor do título e não voltou a cair — quitar,
        // estornar e quitar de novo resolve na segunda
        // quitação, que é quando o dinheiro ficou.
        long acumulado = 0;
        DateTime? resolucao = null;
        foreach (var lancamento in titulo.Lancamentos
                     .OrderBy(l => l.Data))
        {
            var antes = acumulado;
            acumulado += lancamento.PrincipalCentavos;
            if (antes < titulo.ValorCentavos
                && acumulado >= titulo.ValorCentavos)
                resolucao = lancamento.Data;
            else if (acumulado < titulo.ValorCentavos)
                resolucao = null;
        }
        return acumulado >= titulo.ValorCentavos
            ? resolucao
            : null;
    }

    private static decimal? Taxa(long parte, long total)
        => total <= 0
            ? null
            : Math.Round(
                100m * parte / total, 2,
                MidpointRounding.AwayFromZero);

    private static List<RenovacaoContratoResult> MontarRenovacoes(
        IReadOnlyList<DadosContratoRenovacaoResult> contratos,
        DateTime hoje)
    {
        var renovacoes = new List<RenovacaoContratoResult>();
        foreach (var contrato in contratos)
        {
            // Cancelado/encerrado não renova; compra
            // única não tem periodicidade; contrato que
            // ainda não começou não está renovando.
            if (contrato.Status is "cancelado" or "encerrado"
                || contrato.Periodicidade is null
                || contrato.DataInicio.Date > hoje)
                continue;

            // Troca de periodicidade (tarefa 5.6, H7):
            // com troca pendente, a próxima renovação é
            // a virada (dia seguinte ao fim da cobertura
            // de títulos já gerados) já nos termos novos;
            // aplicada, os ciclos andam da âncora do
            // ciclo vigente — título do ciclo novo já
            // gerado adiantado faz a virada ser a
            // renovação mostrada, não a do ano seguinte.
            string periodicidade;
            long valorPeriodo;
            DateTime renovacao;
            if (contrato.PeriodicidadePendente is not null
                && contrato.PrecoUnitarioPendenteCentavos
                    is { } precoNovo
                && contrato.CoberturaFim is { } coberturaFim)
            {
                periodicidade =
                    contrato.PeriodicidadePendente;
                valorPeriodo = CalculoFinanceiro
                    .ValorPeriodoCentavos(
                        contrato.QuantidadePendente
                            ?? contrato.QuantidadeContratada,
                        precoNovo,
                        CalculoFinanceiro
                            .MesesPorPeriodicidade(
                                periodicidade),
                        contrato.DescontoPendentePercentual
                            ?? 0m);
                renovacao = coberturaFim.Date.AddDays(1);
                var mesesNovos = CalculoFinanceiro
                    .MesesPorPeriodicidade(periodicidade);
                while (renovacao < hoje)
                    renovacao = renovacao.AddMonths(mesesNovos);
            }
            else
            {
                periodicidade = contrato.Periodicidade;
                valorPeriodo = contrato.ValorPeriodoCentavos;
                var meses = CalculoFinanceiro
                    .MesesPorPeriodicidade(periodicidade);
                var ancora = contrato.InicioCicloAtual?.Date
                    ?? contrato.DataInicio.Date;
                renovacao = ancora > hoje
                    ? ancora
                    : ancora.AddMonths(meses);
                while (renovacao < hoje)
                    renovacao = renovacao.AddMonths(meses);
            }

            var dias = (renovacao - hoje).Days;
            if (dias > DiasJanelaRenovacao)
                continue;

            renovacoes.Add(new RenovacaoContratoResult(
                contrato.ContratoId,
                contrato.ClienteNome,
                contrato.AplicativoTitulo,
                periodicidade,
                renovacao,
                dias,
                valorPeriodo,
                contrato.Status,
                periodicidade == "anual",
                Suspenso(contrato, hoje)));
        }

        return renovacoes
            .OrderBy(r => r.DataRenovacao)
            .ThenBy(r => r.ClienteNome, StringComparer.Ordinal)
            .ThenBy(r => r.ContratoId)
            .ToList();
    }

    // Suspenso é o estágio 4 APLICADO — o efeito que já
    // vale na licença (E1/E2), a mesma leitura da 5.1:
    // no modo manual, estágio duro calculado aguardando
    // confirmação ainda não suspendeu ninguém. Sem
    // régua gravada não dá para provar o estágio: só o
    // status gravado marca, nunca se inventa prazo.
    private static bool Suspenso(
        DadosContratoRenovacaoResult contrato, DateTime hoje)
    {
        if (contrato.Status == "suspenso")
            return true;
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
        return aplicado.Estagio == 4;
    }
}

public abstract record ObterTaxaRecuperacaoResult
{
    private ObterTaxaRecuperacaoResult() { }
    public sealed record Sucesso(TaxaRecuperacaoResult Painel)
        : ObterTaxaRecuperacaoResult;
    public sealed record ModuloInativo
        : ObterTaxaRecuperacaoResult;
}
