namespace LicenciamentoSoftware.Domain.ValueObjects;

/// <summary>
/// Título de período já quitado, para o recálculo da vigência:
/// meses fotografados no título (D4) e data em que a quitação
/// aconteceu (data da baixa que completou o valor).
/// </summary>
public sealed record TituloQuitado(int MesesFotografados, DateTime DataQuitacao);

/// <summary>
/// Vigência derivada dos títulos quitados (spec Fase 1, seção 4.3,
/// tarefa 1.4): o fim da vigência nunca é edição manual de data —
/// é recalculado do início do contrato, dos dias de teste
/// declarados (decisão 0.4/D2) e dos períodos quitados. Baixa que
/// quita, estorno e primeira ativação passam por aqui, na mesma
/// transação do lançamento, para o estorno desfazer exatamente o
/// que a baixa fez, sem deriva acumulada.
///
/// Regra única da D2: vigência inicial = data de início + dias de
/// teste; cada quitação soma exatamente um período. Exemplo da
/// decisão: início 11/12 + 7 dias de teste = válida até 18/12 sem
/// pagar; quitando o primeiro título mensal, vai a 18/01 — o
/// teste é bônus declarado, somado uma vez só.
///
/// A política pós-quitação é escolha do vendedor gravada no
/// contrato (decisão 0.2):
/// - "fim_vigencia_anterior" (sugestão 0.2-A): o novo período
///   conta do fim da vigência anterior. Pagar adiantado acumula;
///   pagar atrasado não empurra o aniversário.
/// - "data_baixa": o novo período conta da data do pagamento,
///   sem nunca encurtar a vigência já conquistada.
/// - "hibrida": adiantado acumula do fim anterior; atrasado
///   conta da data do pagamento.
///
/// Compra única: provisória na vigência inicial (início + teste)
/// até a última parcela ser quitada; quitada por completo, a
/// licença é definitiva (fim em 31/12/9999) e nunca volta à régua.
/// </summary>
public static class VigenciaFinanceira
{
    /// <summary>Fim de vigência da compra única quitada (definitiva).</summary>
    public static readonly DateTime Definitiva = new(9999, 12, 31);

    /// <summary>
    /// Fim da vigência derivado. <paramref name="titulosQuitados"/>
    /// são os títulos de período quitados, em ordem de número
    /// (compra única não entra aqui: parcela não estende período).
    /// </summary>
    public static DateTime CalcularFim(
        string tipoContrato,
        DateTime dataInicio,
        int periodoTesteDias,
        string? politicaPosQuitacao,
        IReadOnlyList<TituloQuitado> titulosQuitados,
        bool compraUnicaQuitada)
    {
        var fim = dataInicio.Date.AddDays(periodoTesteDias);

        if (tipoContrato == "compra_unica")
            return compraUnicaQuitada ? Definitiva : fim;

        switch (politicaPosQuitacao)
        {
            case "data_baixa":
                foreach (var titulo in titulosQuitados)
                {
                    var candidato = titulo.DataQuitacao.Date
                        .AddMonths(titulo.MesesFotografados);
                    if (candidato > fim) fim = candidato;
                }
                break;

            case "hibrida":
                foreach (var titulo in titulosQuitados)
                {
                    var ancora = titulo.DataQuitacao.Date > fim
                        ? titulo.DataQuitacao.Date
                        : fim;
                    fim = ancora.AddMonths(titulo.MesesFotografados);
                }
                break;

            default: // fim_vigencia_anterior (sugestão 0.2-A)
                var meses = titulosQuitados.Sum(t => t.MesesFotografados);
                fim = fim.AddMonths(meses);
                break;
        }

        return fim;
    }
}
