using FluentAssertions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Encargos do atraso (spec Fase 2, tarefa 2.2, decisão E3,
/// testes T2.2.1 a T2.2.3 na parte pura): função sem relógio
/// escondido — título de R$ 270,00 vencido em 10/12/2026 e data
/// de referência injetada, percentuais da sugestão (multa 2%,
/// juros 1% ao mês pro rata por dia, mês de 30 dias).
/// </summary>
public class EncargosAtrasoTests
{
    private static readonly DateTime Vencimento = new(2026, 12, 10);
    private static readonly ConfiguracaoEncargos Sugestao = new(2m, 1m);

    // T2.2.1 — exemplo fechado da E3: R$ 270,00, 20 dias de
    // atraso → multa R$ 5,40, juros R$ 1,80, total R$ 277,20.
    [Fact]
    public void T221_ExemploDaE3_ConfereCentavoACentavo()
    {
        var composicao = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            Sugestao, []);

        composicao.DiasAtraso.Should().Be(20);
        composicao.SaldoPrincipalCentavos.Should().Be(27_000);
        composicao.MultaCentavos.Should().Be(540);
        composicao.JurosCentavos.Should().Be(180);
        composicao.TotalDevidoCentavos.Should().Be(27_720);
    }

    // T2.2.2 — baixa parcial de R$ 100,00 em 30/12 abate juros,
    // depois multa, depois principal (exemplo da E3): sobram
    // R$ 177,20 de principal, sem multa nem juros abertos no
    // mesmo dia, e os juros futuros incidem sobre o saldo menor.
    [Fact]
    public void T222_ParcialAbateJurosMultaPrincipalEComposicaoFecha()
    {
        var antes = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            Sugestao, []);
        var decomposicao = EncargosAtraso.Decompor(10_000, antes);

        decomposicao.JurosCentavos.Should().Be(180);
        decomposicao.MultaCentavos.Should().Be(540);
        decomposicao.PrincipalCentavos.Should().Be(9_280);

        var lancamentos = new List<LancamentoEncargos>
        {
            new(new DateTime(2026, 12, 30),
                decomposicao.JurosCentavos,
                decomposicao.MultaCentavos,
                decomposicao.PrincipalCentavos),
        };

        var depois = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            Sugestao, lancamentos);
        depois.SaldoPrincipalCentavos.Should().Be(17_720);
        depois.MultaCentavos.Should().Be(0);
        depois.JurosCentavos.Should().Be(0);
        depois.TotalDevidoCentavos.Should().Be(17_720);

        // 30 dias depois, juros só sobre os R$ 177,20 restantes:
        // 177,20 × 1% × 30/30 = R$ 1,77 (arredondamento único).
        var umMesDepois = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2027, 1, 29),
            Sugestao, lancamentos);
        umMesDepois.JurosCentavos.Should().Be(177);
        umMesDepois.MultaCentavos.Should().Be(0);
        umMesDepois.TotalDevidoCentavos.Should().Be(17_897);
    }

    // T2.2.3 — encargos zerados no contrato não cobram nada, e
    // título a vencer (ou no dia do vencimento) não tem encargo.
    [Fact]
    public void T223_EncargosZeradosEAVencerNaoCobram()
    {
        var zerado = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2027, 3, 10),
            new ConfiguracaoEncargos(0m, 0m), []);
        zerado.MultaCentavos.Should().Be(0);
        zerado.JurosCentavos.Should().Be(0);
        zerado.TotalDevidoCentavos.Should().Be(27_000);

        var noVencimento = EncargosAtraso.Calcular(
            27_000, Vencimento, Vencimento, Sugestao, []);
        noVencimento.DiasAtraso.Should().Be(0);
        noVencimento.EncargosCentavos.Should().Be(0);

        var antesDoVencimento = EncargosAtraso.Calcular(
            27_000, Vencimento, Vencimento.AddDays(-5),
            Sugestao, []);
        antesDoVencimento.EncargosCentavos.Should().Be(0);
        antesDoVencimento.TotalDevidoCentavos.Should().Be(27_000);
    }

    // Parcial menor que os encargos não toca o principal:
    // abate juros inteiros e parte da multa; o restante da
    // multa segue aberto e os juros seguem incidindo sobre o
    // principal inteiro.
    [Fact]
    public void ParcialMenorQueEncargos_NaoTocaPrincipal()
    {
        var antes = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            Sugestao, []);
        var decomposicao = EncargosAtraso.Decompor(300, antes);

        decomposicao.JurosCentavos.Should().Be(180);
        decomposicao.MultaCentavos.Should().Be(120);
        decomposicao.PrincipalCentavos.Should().Be(0);

        var depois = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            Sugestao,
            [new LancamentoEncargos(
                new DateTime(2026, 12, 30), 180, 120, 0)]);
        depois.SaldoPrincipalCentavos.Should().Be(27_000);
        depois.MultaCentavos.Should().Be(420);
        depois.JurosCentavos.Should().Be(0);
        depois.TotalDevidoCentavos.Should().Be(27_420);
    }

    // Estorno desfaz a decomposição original: lançamento
    // negativo devolve juros, multa e principal ao aberto, e a
    // composição volta a ser a de antes da baixa (na mesma data
    // de referência).
    [Fact]
    public void Estorno_ReabreDecomposicaoOriginal()
    {
        var lancamentos = new List<LancamentoEncargos>
        {
            new(new DateTime(2026, 12, 30), 180, 540, 9_280),
            new(new DateTime(2026, 12, 30), -180, -540, -9_280),
        };

        var composicao = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            Sugestao, lancamentos);

        composicao.SaldoPrincipalCentavos.Should().Be(27_000);
        composicao.MultaCentavos.Should().Be(540);
        composicao.JurosCentavos.Should().Be(180);
        composicao.TotalDevidoCentavos.Should().Be(27_720);
    }

    // Percentuais são do vendedor, não constantes: multa de
    // 10% e juros de 2% ao mês mudam a conta na hora.
    [Fact]
    public void PercentuaisDoVendedor_MudamAConta()
    {
        var composicao = EncargosAtraso.Calcular(
            27_000, Vencimento, new DateTime(2026, 12, 30),
            new ConfiguracaoEncargos(10m, 2m), []);

        composicao.MultaCentavos.Should().Be(2_700);
        composicao.JurosCentavos.Should().Be(360);
        composicao.TotalDevidoCentavos.Should().Be(30_060);
    }
}
