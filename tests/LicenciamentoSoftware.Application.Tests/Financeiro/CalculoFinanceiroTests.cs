using FluentAssertions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Cálculo do valor do contrato (decisão D4, tarefa 1.2) e dia de
/// vencimento em mês curto (tarefa 1.1).
/// </summary>
public class CalculoFinanceiroTests
{
    // T1.2.1 — Valor = quantidade x unitário mensal x meses x
    // (1 - desconto), calculado no servidor com um único
    // arredondamento. Exemplo da revisão D4: 5 assentos x R$ 50
    // anual com 10% de desconto = R$ 2.700,00.
    [Fact]
    public void ValorPeriodo_ExemploD4_AnualComDesconto()
    {
        CalculoFinanceiro.ValorPeriodoCentavos(
            quantidade: 5, precoUnitarioCentavos: 5_000,
            meses: 12, descontoPercentual: 10m)
            .Should().Be(270_000);
    }

    [Theory]
    [InlineData("mensal", 1)]
    [InlineData("trimestral", 3)]
    [InlineData("quadrimestral", 4)]
    [InlineData("semestral", 6)]
    [InlineData("anual", 12)]
    [InlineData(null, 1)] // compra única
    public void MesesPorPeriodicidade_SeisPeriodicidades(string? periodicidade, int meses)
    {
        CalculoFinanceiro.MesesPorPeriodicidade(periodicidade).Should().Be(meses);
    }

    [Fact]
    public void ValorPeriodo_UmUnicoArredondamento()
    {
        // 1 x 3333 x 3 = 9999; com 10% = 8999,1 -> 8999 centavos.
        CalculoFinanceiro.ValorPeriodoCentavos(1, 3_333, 3, 10m)
            .Should().Be(8_999);
        // Meio centavo arredonda para cima (AwayFromZero):
        // 1 x 1050 x 1 com 5% = 997,5 -> 998.
        CalculoFinanceiro.ValorPeriodoCentavos(1, 1_050, 1, 5m)
            .Should().Be(998);
    }

    [Fact]
    public void DescontoCentavos_FechaAContaAberta()
    {
        var bruto = 5L * 5_000 * 12;
        var desconto = CalculoFinanceiro.DescontoCentavos(5, 5_000, 12, 10m);
        var liquido = CalculoFinanceiro.ValorPeriodoCentavos(5, 5_000, 12, 10m);
        (bruto - desconto).Should().Be(liquido);
        desconto.Should().Be(30_000);
    }

    [Fact]
    public void EquivalenteMensal_AnualComDesconto()
    {
        CalculoFinanceiro.EquivalenteMensalCentavos(270_000, 12)
            .Should().Be(22_500);
        CalculoFinanceiro.EquivalenteMensalCentavos(10_000, 1)
            .Should().Be(10_000);
    }

    // T1.2.3 — Parcelas da compra única: resto dos centavos na
    // primeira parcela e soma exatamente igual ao total.
    [Fact]
    public void ParcelasCompraUnica_RestoNaPrimeiraESomaExata()
    {
        var parcelas = CalculoFinanceiro.ParcelasCompraUnica(100_000, 3);
        parcelas.Should().Equal(33_334, 33_333, 33_333);
        parcelas.Sum().Should().Be(100_000);
    }

    [Fact]
    public void ParcelasCompraUnica_PagamentoUnico()
    {
        CalculoFinanceiro.ParcelasCompraUnica(50_000, 1)
            .Should().Equal(50_000);
    }

    // T1.1.2 — Dia de vencimento 31 em mês curto cai no último dia,
    // sem deslocar o mês seguinte.
    [Theory]
    [InlineData(2027, 1, 31, 31)]
    [InlineData(2027, 2, 31, 28)]
    [InlineData(2028, 2, 31, 29)] // ano bissexto
    [InlineData(2027, 4, 31, 30)]
    [InlineData(2027, 4, 30, 30)]
    [InlineData(2027, 3, 10, 10)]
    public void DataVencimentoNoMes_MesCurtoCaiNoUltimoDia(
        int ano, int mes, int diaVencimento, int diaEsperado)
    {
        CalculoFinanceiro.DataVencimentoNoMes(ano, mes, diaVencimento)
            .Should().Be(new DateTime(ano, mes, diaEsperado));
    }

    [Fact]
    public void CicloPorExtenso_Quadrimestral()
    {
        CalculoFinanceiro.CicloPorExtenso("assinatura", "quadrimestral")
            .Should().Be("a cada 4 meses, 3 cobranças por ano");
        CalculoFinanceiro.CicloPorExtenso("compra_unica", null)
            .Should().Contain("compra única");
    }
}
