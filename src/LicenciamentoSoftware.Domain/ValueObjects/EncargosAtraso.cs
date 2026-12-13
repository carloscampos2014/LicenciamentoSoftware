namespace LicenciamentoSoftware.Domain.ValueObjects;

/// <summary>
/// Percentuais de encargos vigentes do contrato (decisão E3:
/// escolha do vendedor com sugestão pré-selecionada — multa 2%
/// e juros 1% ao mês — gravada como dados em
/// configuracao_regua, nunca constante no código; zerar um
/// percentual desliga aquele encargo).
/// </summary>
public sealed record ConfiguracaoEncargos(
    decimal MultaPercentual,
    decimal JurosMensalPercentual);

/// <summary>
/// Lançamento já gravado de um título (baixa ou estorno) na
/// decomposição da decisão E3, com sinal: baixa entra positiva,
/// estorno entra negativo e desfaz exatamente a decomposição
/// original. Baixa anterior à Fase 2 não tem decomposição
/// registrada: o repositório a entrega como principal integral,
/// que é o que ela abateu de fato.
/// </summary>
public sealed record LancamentoEncargos(
    DateTime Data,
    long JurosCentavos,
    long MultaCentavos,
    long PrincipalCentavos);

/// <summary>
/// Composição aberta do devido de um título na data de
/// referência (tarefa 2.2, decisão E3): saldo de principal,
/// multa e juros ainda abertos, dias de atraso e total devido.
/// É a conta que toda tela de cobrança mostra e que a baixa
/// abate na ordem juros → multa → principal.
/// </summary>
public sealed record ComposicaoDevido(
    long SaldoPrincipalCentavos,
    long MultaCentavos,
    long JurosCentavos,
    int DiasAtraso)
{
    public long EncargosCentavos => MultaCentavos + JurosCentavos;

    public long TotalDevidoCentavos =>
        SaldoPrincipalCentavos + EncargosCentavos;
}

/// <summary>
/// Decomposição de uma baixa (decisão E3): quanto do valor
/// recebido abateu juros, multa e principal, nessa ordem.
/// Gravada na baixa para a trilha fechar a conta; o estorno
/// grava a mesma decomposição e o sinal vem do tipo do
/// lançamento.
/// </summary>
public sealed record DecomposicaoBaixa(
    long JurosCentavos,
    long MultaCentavos,
    long PrincipalCentavos);

/// <summary>
/// Encargos do atraso calculados na leitura (spec Fase 2,
/// tarefa 2.2, decisões E1/E3/E7): função pura, sem relógio
/// escondido — recebe valor, vencimento, data de referência,
/// percentuais vigentes e os lançamentos já gravados, e devolve
/// a composição aberta. Nada de encargo gravado "congelado" em
/// título aberto: o valor de ontem não é reutilizado hoje.
///
/// Regras (seção 4.3 da spec):
/// - Título a vencer (referência até o vencimento) não tem
///   encargo; título vencido tem multa percentual uma vez
///   sobre o saldo de principal vencido e juros mensais pro
///   rata por dia de atraso (mês de 30 dias, como no exemplo
///   da E3: R$ 270,00 × 1% × 20/30 = R$ 1,80).
/// - Juros incidem sobre o saldo de principal de cada trecho
///   entre lançamentos: parcial que abate principal faz os
///   juros futuros incidirem sobre o saldo menor, como no
///   exemplo da E3. Encargo já abatido por baixa anterior não
///   é cobrado de novo; estorno reabre a decomposição original.
/// - Arredondamento único em centavos por componente exibido
///   (metade para cima, longe de zero).
/// - Baixa parcial abate juros, depois multa, depois
///   principal; quitar é pagar o total devido na data da
///   baixa — só então o principal zera e a vigência estende.
/// </summary>
public static class EncargosAtraso
{
    public static ComposicaoDevido Calcular(
        long valorTituloCentavos,
        DateTime vencimento,
        DateTime dataReferencia,
        ConfiguracaoEncargos configuracao,
        IReadOnlyList<LancamentoEncargos> lancamentos)
    {
        var referencia = dataReferencia.Date;
        var venc = vencimento.Date;
        var diasAtraso = Math.Max((referencia - venc).Days, 0);

        // Só lançamento até a referência entra na conta: baixa
        // retroativa lançada depois não muda a composição de
        // uma data passada já consultada, e a decomposição de
        // uma baixa é calculada na data dela.
        var vigentes = lancamentos
            .Where(l => l.Data.Date <= referencia)
            .OrderBy(l => l.Data.Date)
            .ToList();

        var principalAbatido = vigentes.Sum(l => l.PrincipalCentavos);
        var saldoPrincipal = Math.Max(
            valorTituloCentavos - principalAbatido, 0);

        if (diasAtraso == 0 || saldoPrincipal == 0)
            return new ComposicaoDevido(
                saldoPrincipal, 0, 0, diasAtraso);

        // Multa: percentual uma vez sobre o saldo vencido,
        // menos a multa já abatida (estorno devolve).
        var multaTotal = ArredondarCentavos(
            saldoPrincipal * configuracao.MultaPercentual / 100m);
        var multaAberta = Math.Max(
            multaTotal - vigentes.Sum(l => l.MultaCentavos), 0);

        // Juros: pro rata por dia sobre o saldo de principal de
        // cada trecho. O saldo inicial do atraso é o valor
        // menos o principal abatido até o vencimento; cada
        // lançamento posterior que mexe no principal abre um
        // trecho novo com o saldo resultante.
        var saldoTrecho = valorTituloCentavos - vigentes
            .Where(l => l.Data.Date <= venc)
            .Sum(l => l.PrincipalCentavos);
        var inicioTrecho = venc;
        var jurosAcumulados = 0m;
        foreach (var lancamento in vigentes
                     .Where(l => l.Data.Date > venc
                                 && l.PrincipalCentavos != 0))
        {
            jurosAcumulados += JurosDoTrecho(
                saldoTrecho, inicioTrecho, lancamento.Data.Date,
                configuracao.JurosMensalPercentual);
            saldoTrecho -= lancamento.PrincipalCentavos;
            inicioTrecho = lancamento.Data.Date;
        }
        jurosAcumulados += JurosDoTrecho(
            saldoTrecho, inicioTrecho, referencia,
            configuracao.JurosMensalPercentual);

        var jurosAbertos = Math.Max(
            ArredondarCentavos(jurosAcumulados)
                - vigentes.Sum(l => l.JurosCentavos),
            0);

        return new ComposicaoDevido(
            saldoPrincipal, multaAberta, jurosAbertos, diasAtraso);
    }

    /// <summary>
    /// Ordem de abatimento da baixa parcial (decisão E3):
    /// juros, depois multa, depois principal. Valor acima do
    /// total devido não decompõe — quem chama rejeita o
    /// excedente antes (conciliação é a Fase 4).
    /// </summary>
    public static DecomposicaoBaixa Decompor(
        long valorCentavos, ComposicaoDevido composicao)
    {
        var juros = Math.Min(valorCentavos, composicao.JurosCentavos);
        var restante = valorCentavos - juros;
        var multa = Math.Min(restante, composicao.MultaCentavos);
        var principal = restante - multa;
        return new DecomposicaoBaixa(juros, multa, principal);
    }

    private static decimal JurosDoTrecho(
        long saldoCentavos, DateTime inicio, DateTime fim,
        decimal jurosMensalPercentual)
    {
        var dias = (fim - inicio).Days;
        if (dias <= 0 || saldoCentavos <= 0)
            return 0m;
        return saldoCentavos * jurosMensalPercentual / 100m * dias / 30m;
    }

    private static long ArredondarCentavos(decimal valor)
        => (long)Math.Round(valor, MidpointRounding.AwayFromZero);
}
