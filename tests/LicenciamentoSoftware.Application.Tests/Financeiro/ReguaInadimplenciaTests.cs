using FluentAssertions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Cálculo do estágio da régua de inadimplência (spec Fase 2,
/// tarefa 2.1, testes T2.1.1 a T2.1.3 na parte pura): função
/// sem relógio escondido — título vencido em 10/09/2026 e data
/// de referência injetada. Prazos são os da sugestão 0.1 por
/// periodicidade, com cancelamento aos 90 dias (decisão E5).
/// Leitura dos estágios é a interpretação A1 registrada na
/// spec: 1 no primeiro dia de atraso, 2 no restante da
/// carência, 3 até a véspera da suspensão.
/// </summary>
public class ReguaInadimplenciaTests
{
    private static readonly DateTime Vencimento = new(2026, 9, 10);
    private static readonly Guid TituloId = Guid.NewGuid();

    private static TituloAbertoRegua Titulo(
        DateTime vencimento, long saldo = 27_000, string status = "aberto",
        int numero = 1)
        => new(TituloId, numero, vencimento, saldo, status);

    // T2.1.1 — cada periodicidade, título vencido em cada faixa
    // produz o estágio esperado com os prazos da 0.1.
    // diasAtraso: 0 a vencer; 1 vencido; 2 tolerância; fim da
    // carência ainda tolerância; carência+1 restrito; véspera
    // da suspensão ainda restrito; suspensão suspenso; 89 ainda
    // suspenso; 90 cancelado (E5).
    [Theory]
    [InlineData(5, 14, 15)]    // mensal
    [InlineData(7, 24, 25)]    // trimestral
    [InlineData(10, 34, 35)]   // quadrimestral
    [InlineData(10, 44, 45)]   // semestral
    [InlineData(15, 59, 60)]   // anual
    public void T211_CadaFaixaDeAtraso_ProduzEstagioEsperado(
        int carencia, int ateRestrito, int suspensao)
    {
        var prazos = new PrazosRegua(
            carencia, ateRestrito, suspensao, suspensao, 90);
        var titulos = new[] { Titulo(Vencimento) };

        int Estagio(int diasAtraso) => ReguaInadimplencia.Calcular(
            "ativo", titulos, prazos,
            Vencimento.AddDays(diasAtraso)).Estagio;

        Estagio(0).Should().Be(0);
        Estagio(1).Should().Be(1);
        Estagio(2).Should().Be(2);
        Estagio(carencia).Should().Be(2);
        Estagio(carencia + 1).Should().Be(3);
        Estagio(suspensao - 1).Should().Be(3);
        Estagio(suspensao).Should().Be(4);
        Estagio(89).Should().Be(4);
        Estagio(90).Should().Be(5);
    }

    [Fact]
    public void T211_StatusFinanceiroEDiasAtraso_AcompanhamEstagio()
    {
        var prazos = new PrazosRegua(5, 14, 15, 15, 90);
        var titulos = new[] { Titulo(Vencimento) };

        var restrita = ReguaInadimplencia.Calcular(
            "ativo", titulos, prazos, Vencimento.AddDays(10));
        restrita.Estagio.Should().Be(3);
        restrita.StatusFinanceiro.Should().Be("restrita");
        restrita.DiasAtraso.Should().Be(10);
        restrita.TituloQueMandaId.Should().Be(TituloId);
        restrita.VencimentoTituloQueManda.Should().Be(Vencimento);
        restrita.SaldoTituloQueMandaCentavos.Should().Be(27_000);
        // Próximo marco: suspensão aos 15 dias.
        restrita.ProximoEstagio.Should().Be(4);
        restrita.ProximoMarcoEm.Should().Be(Vencimento.AddDays(15));

        var aVencer = ReguaInadimplencia.Calcular(
            "ativo", titulos, prazos, Vencimento.AddDays(-3));
        aVencer.Estagio.Should().Be(0);
        aVencer.StatusFinanceiro.Should().Be("a_vencer");
        aVencer.DiasAtraso.Should().Be(0);
        aVencer.ProximoEstagio.Should().Be(1);
        aVencer.ProximoMarcoEm.Should().Be(Vencimento.AddDays(1));
    }

    // T2.1.3 (parte pura) — título baixado/cancelado/renegociado
    // e saldo zerado não mandam; sem título aberto, estágio 0
    // (compra única quitada nunca entra na régua).
    [Fact]
    public void T213_SemTituloAbertoComSaldo_NuncaEntraNaRegua()
    {
        var prazos = new PrazosRegua(5, 14, 15, 15, 90);
        var referencia = Vencimento.AddDays(120);

        ReguaInadimplencia.Calcular(
                "ativo", [], prazos, referencia)
            .Estagio.Should().Be(0);
        ReguaInadimplencia.Calcular(
                "ativo", [Titulo(Vencimento, status: "baixado")],
                prazos, referencia)
            .Estagio.Should().Be(0);
        ReguaInadimplencia.Calcular(
                "ativo", [Titulo(Vencimento, status: "renegociado")],
                prazos, referencia)
            .Estagio.Should().Be(0);
        ReguaInadimplencia.Calcular(
                "ativo", [Titulo(Vencimento, saldo: 0)],
                prazos, referencia)
            .Estagio.Should().Be(0);
    }

    // T2.1.3 (parte pura) — o mais antigo em aberto manda
    // (ambiguidade A4), mesmo com título novo também vencido.
    [Fact]
    public void T213_TituloMaisAntigoEmAberto_MandaNoEstagio()
    {
        var prazos = new PrazosRegua(5, 14, 15, 15, 90);
        var antigo = Titulo(Vencimento, numero: 1);
        var novo = new TituloAbertoRegua(
            Guid.NewGuid(), 2, Vencimento.AddDays(30), 27_000, "aberto");

        var resultado = ReguaInadimplencia.Calcular(
            "ativo", [novo, antigo], prazos, Vencimento.AddDays(40));

        resultado.TituloQueMandaId.Should().Be(TituloId);
        resultado.DiasAtraso.Should().Be(40);
        resultado.Estagio.Should().Be(4);
    }

    [Fact]
    public void ContratoCanceladoOuEncerrado_DevolveEstadoFinal()
    {
        var prazos = new PrazosRegua(5, 14, 15, 15, 90);
        var titulos = new[] { Titulo(Vencimento) };
        var referencia = Vencimento.AddDays(10);

        var cancelado = ReguaInadimplencia.Calcular(
            "cancelado", titulos, prazos, referencia);
        cancelado.Estagio.Should().Be(5);
        cancelado.StatusFinanceiro.Should().Be("cancelada");

        var encerrado = ReguaInadimplencia.Calcular(
            "encerrado", titulos, prazos, referencia);
        encerrado.Estagio.Should().Be(0);
    }

    // Decisão E7: o "hoje" da régua é a data em
    // America/Sao_Paulo — 02:30 UTC ainda é 23:30 do dia
    // anterior em São Paulo (UTC-3, sem horário de verão).
    [Fact]
    public void E7_DataReferencia_EhDataDeSaoPaulo()
    {
        var agoraUtc = new DateTimeOffset(
            2026, 12, 13, 2, 30, 0, TimeSpan.Zero);

        ReguaInadimplencia.DataReferencia(agoraUtc)
            .Should().Be(new DateTime(2026, 12, 12));
    }
}
