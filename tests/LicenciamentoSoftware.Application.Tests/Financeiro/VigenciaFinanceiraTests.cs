using FluentAssertions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Vigência derivada dos títulos quitados (spec 4.3, tarefa 1.4,
/// testes T1.4.1/T1.4.2/T1.4.4): início + teste declarado + um
/// período por quitação, conforme a política pós-quitação do
/// contrato (decisão 0.2). Exemplo da D2: início 11/12 + 7 dias
/// de teste = válida até 18/12 sem pagar; quitando o mensal,
/// 18/01 — teste é bônus somado uma vez só.
/// </summary>
public class VigenciaFinanceiraTests
{
    private static readonly DateTime Inicio = new(2026, 12, 11);

    [Fact]
    public void SemBaixa_VigenciaInicialEhSoOTesteDeclarado()
    {
        VigenciaFinanceira.CalcularFim(
                "assinatura", Inicio, 7, "fim_vigencia_anterior", [], false)
            .Should().Be(new DateTime(2026, 12, 18));

        // Teste zerado pelo vendedor: sem dias extras.
        VigenciaFinanceira.CalcularFim(
                "assinatura", Inicio, 0, "fim_vigencia_anterior", [], false)
            .Should().Be(Inicio);
    }

    [Theory]
    [InlineData(1, "2027-01-18")]   // mensal
    [InlineData(3, "2027-03-18")]   // trimestral
    [InlineData(4, "2027-04-18")]   // quadrimestral
    [InlineData(6, "2027-06-18")]   // semestral
    [InlineData(12, "2027-12-18")]  // anual
    public void Quitacao_EstendeExatamenteUmPeriodo(
        int meses, string fimEsperado)
    {
        var fim = VigenciaFinanceira.CalcularFim(
            "assinatura", Inicio, 7, "fim_vigencia_anterior",
            [new TituloQuitado(meses, Inicio)], false);

        fim.Should().Be(DateTime.Parse(fimEsperado,
            System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void PagarAdiantado_AcumulaPeriodosNuncaEncurta()
    {
        // Dois títulos mensais quitados de uma vez (adiantado):
        // acumula os dois períodos sobre o fim anterior.
        var fim = VigenciaFinanceira.CalcularFim(
            "assinatura", Inicio, 7, "fim_vigencia_anterior",
            [
                new TituloQuitado(1, Inicio),
                new TituloQuitado(1, Inicio),
            ], false);

        fim.Should().Be(new DateTime(2027, 2, 18));
    }

    [Fact]
    public void PagarAtrasado_FimVigenciaAnteriorNaoEmpurraAniversario()
    {
        // Quitacao 40 dias depois do início: pela sugestão 0.2-A o
        // período conta do fim anterior (18/12 -> 18/01), não da
        // data do pagamento.
        var fim = VigenciaFinanceira.CalcularFim(
            "assinatura", Inicio, 7, "fim_vigencia_anterior",
            [new TituloQuitado(1, Inicio.AddDays(40))], false);

        fim.Should().Be(new DateTime(2027, 1, 18));
    }

    [Fact]
    public void PoliticaDataBaixa_ContaDoPagamentoSemEncurtar()
    {
        // Atrasado: conta da data do pagamento.
        VigenciaFinanceira.CalcularFim(
                "assinatura", Inicio, 7, "data_baixa",
                [new TituloQuitado(1, new DateTime(2027, 1, 20))], false)
            .Should().Be(new DateTime(2027, 2, 20));

        // Adiantado demais não encurta o já conquistado.
        VigenciaFinanceira.CalcularFim(
                "assinatura", Inicio, 7, "data_baixa",
                [
                    new TituloQuitado(1, Inicio),
                    new TituloQuitado(1, Inicio),
                ], false)
            .Should().Be(new DateTime(2027, 1, 18));
    }

    [Fact]
    public void PoliticaHibrida_AdiantadoAcumulaAtrasadoContaDoPagamento()
    {
        // Adiantado: acumula do fim anterior.
        VigenciaFinanceira.CalcularFim(
                "assinatura", Inicio, 7, "hibrida",
                [
                    new TituloQuitado(1, Inicio),
                    new TituloQuitado(1, Inicio),
                ], false)
            .Should().Be(new DateTime(2027, 2, 18));

        // Atrasado: conta da data do pagamento.
        VigenciaFinanceira.CalcularFim(
                "assinatura", Inicio, 7, "hibrida",
                [new TituloQuitado(1, new DateTime(2027, 1, 20))], false)
            .Should().Be(new DateTime(2027, 2, 20));
    }

    [Fact]
    public void CompraUnica_ProvisoriaNoTesteDefinitivaNaQuitacao()
    {
        VigenciaFinanceira.CalcularFim(
                "compra_unica", Inicio, 7, "fim_vigencia_anterior",
                [], compraUnicaQuitada: false)
            .Should().Be(new DateTime(2026, 12, 18));

        VigenciaFinanceira.CalcularFim(
                "compra_unica", Inicio, 7, "fim_vigencia_anterior",
                [], compraUnicaQuitada: true)
            .Should().Be(VigenciaFinanceira.Definitiva);
    }
}
