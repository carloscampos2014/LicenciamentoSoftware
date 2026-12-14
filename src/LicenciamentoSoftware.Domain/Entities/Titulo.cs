using LicenciamentoSoftware.Domain.Exceptions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Domain.Entities;

/// <summary>
/// Título a receber gerado a partir de um contrato (Fase 1,
/// tarefa 1.3). Recorrente: um título por período, numerado em
/// sequência, com período de referência e vencimento escolhido
/// pelo vendedor na geração (decisão D3). Compra única: um título
/// só, ou um por parcela (decisões D2/D4). O valor é calculado no
/// servidor e fotografado com os componentes — mudar preço ou
/// desconto do contrato depois não altera título já gerado (D4).
///
/// Situação: o banco guarda aberto/baixado/cancelado/renegociado;
/// "a vencer" e "vencido" são calculados da data na exibição, sem
/// job e sem edição manual. Título renegociado (tarefa 2.7,
/// decisão E4) nunca é apagado nem baixado: o acordo nasce em
/// título(s) novo(s) do tipo "renegociacao", ligado(s) a ele por
/// TituloOrigemId, e a cadeia original -> acordo fica visível.
/// </summary>
public sealed class Titulo
{
    public Guid Id { get; private set; }
    public Guid ContratoId { get; private set; }
    public int Numero { get; private set; }
    public string Tipo { get; private set; } = string.Empty;
    public long ValorCentavos { get; private set; }
    public DateTime Vencimento { get; private set; }
    public string Status { get; private set; } = "aberto";
    public DateTime? PeriodoInicio { get; private set; }
    public DateTime? PeriodoFim { get; private set; }
    public int QuantidadeFotografada { get; private set; }
    public long PrecoUnitarioCentavos { get; private set; }
    public int MesesFotografados { get; private set; }
    public decimal DescontoPercentual { get; private set; }
    public DateTime CriadoEm { get; private set; }
    public Guid? TituloOrigemId { get; private set; }

    private Titulo() { }

    /// <summary>
    /// Título de um período de assinatura. O período de referência
    /// é [inicio, inicio + meses - 1 dia]; o vencimento é o que o
    /// vendedor escolheu na geração (D3).
    /// </summary>
    public static Titulo GerarPeriodo(
        Guid contratoId,
        int numero,
        DateTime periodoInicio,
        int meses,
        DateTime vencimento,
        int quantidade,
        long precoUnitarioCentavos,
        decimal descontoPercentual)
    {
        ValidarComum(contratoId, numero, quantidade, precoUnitarioCentavos);
        if (meses < 1)
            throw new DomainException("Período do título deve ter ao menos 1 mês.");

        return new Titulo
        {
            Id = Guid.NewGuid(),
            ContratoId = contratoId,
            Numero = numero,
            Tipo = "periodo",
            ValorCentavos = CalculoFinanceiro.ValorPeriodoCentavos(
                quantidade, precoUnitarioCentavos, meses, descontoPercentual),
            Vencimento = vencimento.Date,
            Status = "aberto",
            PeriodoInicio = periodoInicio.Date,
            PeriodoFim = periodoInicio.Date.AddMonths(meses).AddDays(-1),
            QuantidadeFotografada = quantidade,
            PrecoUnitarioCentavos = precoUnitarioCentavos,
            MesesFotografados = meses,
            DescontoPercentual = descontoPercentual,
            CriadoEm = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Parcelas da compra única (uma só quando não parcelada).
    /// Total = quantidade x unitário da compra x (1 - desconto),
    /// dividido com o resto dos centavos na primeira parcela (D4).
    /// A primeira vence na data escolhida (sugestão D2: início do
    /// contrato); as seguintes, mensalmente no dia de vencimento
    /// do contrato, com clamp em mês curto.
    /// </summary>
    public static IReadOnlyList<Titulo> GerarParcelasCompraUnica(
        Guid contratoId,
        DateTime primeiroVencimento,
        int diaVencimento,
        int numeroParcelas,
        int quantidade,
        long precoUnitarioCentavos,
        decimal descontoPercentual)
    {
        ValidarComum(contratoId, 1, quantidade, precoUnitarioCentavos);
        if (diaVencimento is < 1 or > 31)
            throw new DomainException("Dia de vencimento deve estar entre 1 e 31.");

        var total = CalculoFinanceiro.ValorPeriodoCentavos(
            quantidade, precoUnitarioCentavos, 1, descontoPercentual);
        var valores = CalculoFinanceiro.ParcelasCompraUnica(total, numeroParcelas);

        var titulos = new List<Titulo>(numeroParcelas);
        for (var i = 0; i < numeroParcelas; i++)
        {
            DateTime vencimento;
            if (i == 0)
            {
                vencimento = primeiroVencimento.Date;
            }
            else
            {
                var mes = primeiroVencimento.Date.AddMonths(i);
                vencimento = CalculoFinanceiro.DataVencimentoNoMes(
                    mes.Year, mes.Month, diaVencimento);
            }

            titulos.Add(new Titulo
            {
                Id = Guid.NewGuid(),
                ContratoId = contratoId,
                Numero = i + 1,
                Tipo = "parcela_compra_unica",
                ValorCentavos = valores[i],
                Vencimento = vencimento,
                Status = "aberto",
                PeriodoInicio = null,
                PeriodoFim = null,
                QuantidadeFotografada = quantidade,
                PrecoUnitarioCentavos = precoUnitarioCentavos,
                MesesFotografados = 1,
                DescontoPercentual = descontoPercentual,
                CriadoEm = DateTime.UtcNow,
            });
        }
        return titulos;
    }

    /// <summary>
    /// Título pro-rata da ampliação no meio do ciclo (tarefa 1.5,
    /// decisão 0.3 regra A1 do vendedor): cobra só o delta de
    /// quantidade, proporcional aos dias restantes do período
    /// corrente. A fotografia guarda o delta e os componentes do
    /// período; o período de referência é o período corrente.
    /// Quitar pro-rata não estende vigência — quem estende é o
    /// título de período (seção 4.3).
    /// </summary>
    public static Titulo GerarProRata(
        Guid contratoId,
        int numero,
        DateTime periodoInicio,
        DateTime periodoFim,
        DateTime vencimento,
        int deltaQuantidade,
        long precoUnitarioCentavos,
        int meses,
        decimal descontoPercentual,
        int diasRestantes,
        int diasPeriodo)
    {
        ValidarComum(contratoId, numero, deltaQuantidade, precoUnitarioCentavos);
        if (meses < 1)
            throw new DomainException("Período do título deve ter ao menos 1 mês.");

        return new Titulo
        {
            Id = Guid.NewGuid(),
            ContratoId = contratoId,
            Numero = numero,
            Tipo = "pro_rata",
            ValorCentavos = CalculoFinanceiro.ValorProRataCentavos(
                deltaQuantidade, precoUnitarioCentavos, meses,
                descontoPercentual, diasRestantes, diasPeriodo),
            Vencimento = vencimento.Date,
            Status = "aberto",
            PeriodoInicio = periodoInicio.Date,
            PeriodoFim = periodoFim.Date,
            QuantidadeFotografada = deltaQuantidade,
            PrecoUnitarioCentavos = precoUnitarioCentavos,
            MesesFotografados = meses,
            DescontoPercentual = descontoPercentual,
            CriadoEm = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Ampliação em compra única (tarefa 1.5): assento/máquina
    /// novo é uma compra única nova do delta (planejamento,
    /// seção de compra única por quantidade) — título de parcela
    /// avulsa com o valor integral do delta, sem pro-rata porque
    /// não há período recorrente. Entra na quitação da compra
    /// única: licença só é definitiva com ele baixado também.
    /// </summary>
    public static Titulo GerarParcelaAmpliacaoCompraUnica(
        Guid contratoId,
        int numero,
        DateTime vencimento,
        int deltaQuantidade,
        long precoUnitarioCentavos,
        decimal descontoPercentual)
    {
        ValidarComum(contratoId, numero, deltaQuantidade, precoUnitarioCentavos);

        return new Titulo
        {
            Id = Guid.NewGuid(),
            ContratoId = contratoId,
            Numero = numero,
            Tipo = "parcela_compra_unica",
            ValorCentavos = CalculoFinanceiro.ValorPeriodoCentavos(
                deltaQuantidade, precoUnitarioCentavos, 1, descontoPercentual),
            Vencimento = vencimento.Date,
            Status = "aberto",
            PeriodoInicio = null,
            PeriodoFim = null,
            QuantidadeFotografada = deltaQuantidade,
            PrecoUnitarioCentavos = precoUnitarioCentavos,
            MesesFotografados = 1,
            DescontoPercentual = descontoPercentual,
            CriadoEm = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Título do acordo de renegociação (tarefa 2.7, decisão
    /// E4): tipo próprio "renegociacao" — reagendar com o tipo do
    /// original colidiria com a unicidade de período — numerado
    /// em sequência dentro do tipo e ligado ao original por
    /// TituloOrigemId. O valor é o saldo renegociado já fechado
    /// pelo handler (principal + encargos incorporados − perdão;
    /// na junção, mais o valor do período seguinte), nunca
    /// recalculado aqui da fotografia. Período de referência e
    /// fotografia vêm do original; na junção, o período cobre
    /// também o seguinte e os meses somam os dois períodos, para
    /// a vigência estender os dois só na quitação do acordo e a
    /// geração do próximo título não duplicar o período juntado.
    /// </summary>
    public static Titulo GerarRenegociacao(
        Guid contratoId,
        int numero,
        Guid tituloOrigemId,
        long valorCentavos,
        DateTime vencimento,
        DateTime? periodoInicio,
        DateTime? periodoFim,
        int quantidade,
        long precoUnitarioCentavos,
        int meses,
        decimal descontoPercentual)
    {
        ValidarComum(contratoId, numero, quantidade, precoUnitarioCentavos);
        if (tituloOrigemId == Guid.Empty)
            throw new DomainException(
                "Título do acordo precisa do título original.");
        if (valorCentavos <= 0)
            throw new DomainException(
                "Valor do acordo deve ser maior que zero.");
        if (meses < 1)
            throw new DomainException(
                "Meses fotografados do acordo devem ser ao menos 1.");

        return new Titulo
        {
            Id = Guid.NewGuid(),
            ContratoId = contratoId,
            Numero = numero,
            Tipo = "renegociacao",
            ValorCentavos = valorCentavos,
            Vencimento = vencimento.Date,
            Status = "aberto",
            PeriodoInicio = periodoInicio?.Date,
            PeriodoFim = periodoFim?.Date,
            QuantidadeFotografada = quantidade,
            PrecoUnitarioCentavos = precoUnitarioCentavos,
            MesesFotografados = meses,
            DescontoPercentual = descontoPercentual,
            CriadoEm = DateTime.UtcNow,
            TituloOrigemId = tituloOrigemId,
        };
    }

    /// <summary>
    /// Situação exibida (tarefa 1.3, teste T1.3.4): título aberto
    /// com vencimento hoje ou no futuro é "a vencer"; vencido
    /// ontem ou antes é "vencido". Baixado/cancelado/renegociado
    /// são o status gravado — renegociado sai do cálculo da
    /// régua e quem pode vencer de novo é o título do acordo.
    /// </summary>
    public static string SituacaoExibida(
        string status, DateTime vencimento, DateTime hoje)
    {
        if (status != "aberto") return status;
        return vencimento.Date < hoje.Date ? "vencido" : "a_vencer";
    }

    private static void ValidarComum(
        Guid contratoId, int numero, int quantidade, long precoUnitarioCentavos)
    {
        if (contratoId == Guid.Empty)
            throw new DomainException("Contrato do título é obrigatório.");
        if (numero < 1)
            throw new DomainException("Número do título deve ser ao menos 1.");
        if (quantidade < 1)
            throw new DomainException("Quantidade deve ser ao menos 1.");
        if (precoUnitarioCentavos <= 0)
            throw new DomainException("Preço unitário deve ser maior que zero.");
    }
}
