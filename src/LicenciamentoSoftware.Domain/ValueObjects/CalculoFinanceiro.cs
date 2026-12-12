namespace LicenciamentoSoftware.Domain.ValueObjects;

/// <summary>
/// Cálculos puros do módulo financeiro (Fase 1, decisões D3/D4 e
/// tarefa 1.1). Dinheiro sempre em centavos inteiros; datas de
/// vencimento/vigência sem hora. Nenhum prazo da régua mora aqui:
/// prazos são dados em configuracao_regua, nunca constantes.
/// </summary>
public static class CalculoFinanceiro
{
    /// <summary>Meses de cada periodicidade de assinatura.</summary>
    public static int MesesPorPeriodicidade(string? periodicidade) => periodicidade switch
    {
        "mensal"        => 1,
        "trimestral"    => 3,
        "quadrimestral" => 4,
        "semestral"     => 6,
        "anual"         => 12,
        // Compra única (sem periodicidade): o unitário já é o da compra.
        _               => 1,
    };

    /// <summary>
    /// Ciclo da periodicidade por extenso, como aparece na tela e no
    /// detalhe do contrato (tarefa 1.1) — nunca só pelo nome.
    /// </summary>
    public static string CicloPorExtenso(string tipo, string? periodicidade)
    {
        if (tipo == "compra_unica")
            return "compra única, sem recorrência";

        return periodicidade switch
        {
            "mensal"        => "todo mês, 12 cobranças por ano",
            "trimestral"    => "a cada 3 meses, 4 cobranças por ano",
            "quadrimestral" => "a cada 4 meses, 3 cobranças por ano",
            "semestral"     => "a cada 6 meses, 2 cobranças por ano",
            "anual"         => "uma vez por ano, 1 cobrança por ano",
            _               => periodicidade ?? string.Empty,
        };
    }

    /// <summary>
    /// Valor do período em centavos (decisão D4):
    /// quantidade x unitário mensal x meses x (1 - desconto),
    /// com um único arredondamento para centavos no resultado final.
    /// </summary>
    public static long ValorPeriodoCentavos(
        int quantidade,
        long precoUnitarioCentavos,
        int meses,
        decimal descontoPercentual)
    {
        var bruto = (decimal)quantidade * precoUnitarioCentavos * meses;
        var liquido = bruto * (1m - descontoPercentual / 100m);
        return (long)Math.Round(liquido, 0, MidpointRounding.AwayFromZero);
    }

    /// <summary>Desconto em centavos, para a conta aberta na tela fechar.</summary>
    public static long DescontoCentavos(
        int quantidade,
        long precoUnitarioCentavos,
        int meses,
        decimal descontoPercentual)
    {
        var bruto = (long)quantidade * precoUnitarioCentavos * meses;
        return bruto - ValorPeriodoCentavos(
            quantidade, precoUnitarioCentavos, meses, descontoPercentual);
    }

    /// <summary>Equivalente mensal do valor do período, em centavos.</summary>
    public static long EquivalenteMensalCentavos(long valorPeriodoCentavos, int meses)
    {
        if (meses <= 1) return valorPeriodoCentavos;
        return (long)Math.Round(
            valorPeriodoCentavos / (decimal)meses, 0, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Parcelas da compra única (decisão D4): divide o total pelo
    /// número de parcelas e o resto dos centavos vai na primeira.
    /// A soma das parcelas é exatamente o total.
    /// </summary>
    public static IReadOnlyList<long> ParcelasCompraUnica(
        long totalCentavos, int numeroParcelas)
    {
        if (numeroParcelas < 1)
            throw new ArgumentOutOfRangeException(
                nameof(numeroParcelas), "Número de parcelas deve ser ao menos 1.");

        var baseParcela = totalCentavos / numeroParcelas;
        var resto = totalCentavos - baseParcela * numeroParcelas;

        var parcelas = new long[numeroParcelas];
        for (var i = 0; i < numeroParcelas; i++)
            parcelas[i] = baseParcela;
        parcelas[0] += resto;
        return parcelas;
    }

    /// <summary>
    /// Data de vencimento no mês/ano pedidos a partir do dia do
    /// contrato (1 a 31): em mês curto cai no último dia do mês,
    /// sem deslocar os meses seguintes (tarefa 1.1, teste T1.1.2).
    /// </summary>
    public static DateTime DataVencimentoNoMes(int ano, int mes, int diaVencimento)
    {
        var ultimoDia = DateTime.DaysInMonth(ano, mes);
        return new DateTime(ano, mes, Math.Min(diaVencimento, ultimoDia));
    }

    /// <summary>
    /// Valor pro-rata da ampliação no meio do ciclo (decisão 0.3,
    /// regra A1 do vendedor): delta de quantidade x unitário
    /// mensal x meses do período x (1 - desconto), proporcional
    /// aos dias restantes do período corrente, com um único
    /// arredondamento para centavos no resultado final (D4).
    /// Dias restantes contam o dia da ampliação e o último dia
    /// do período, inclusive.
    /// </summary>
    public static long ValorProRataCentavos(
        int deltaQuantidade,
        long precoUnitarioCentavos,
        int meses,
        decimal descontoPercentual,
        int diasRestantes,
        int diasPeriodo)
    {
        if (diasPeriodo < 1)
            throw new ArgumentOutOfRangeException(
                nameof(diasPeriodo), "Período deve ter ao menos 1 dia.");
        if (diasRestantes < 0 || diasRestantes > diasPeriodo)
            throw new ArgumentOutOfRangeException(
                nameof(diasRestantes),
                "Dias restantes fora do período.");

        var bruto = (decimal)deltaQuantidade * precoUnitarioCentavos * meses;
        var liquido = bruto * (1m - descontoPercentual / 100m)
            * diasRestantes / diasPeriodo;
        return (long)Math.Round(liquido, 0, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Período de referência que contém a data, a partir da data
    /// de início do contrato em ciclos de <paramref name="meses"/>
    /// meses: [início, início + meses - 1 dia]. Data anterior ao
    /// início cai no primeiro período. É o período corrente da
    /// ampliação pro-rata (tarefa 1.5).
    /// </summary>
    public static (DateTime Inicio, DateTime Fim) PeriodoCorrente(
        DateTime dataInicio, int meses, DateTime data)
    {
        if (meses < 1)
            throw new ArgumentOutOfRangeException(
                nameof(meses), "Período deve ter ao menos 1 mês.");

        var inicio = dataInicio.Date;
        var referencia = data.Date < inicio ? inicio : data.Date;
        while (inicio.AddMonths(meses) <= referencia)
            inicio = inicio.AddMonths(meses);
        return (inicio, inicio.AddMonths(meses).AddDays(-1));
    }
}
