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

    // T2.6.1/T2.6.2 + T5.4.1 — matriz do estágio aplicado
    // depois da H2 (Fase 5, tarefa 5.4): o modo histórico
    // gravado não decide mais nada — 3/4 só valem com a
    // aplicação automática gravada pelo job (sem gravação,
    // teto em tolerância nos dois modos, sem aguardar
    // clique); o 5 continua segurando em suspenso até o
    // vendedor confirmar, e aguardando confirmação é só
    // dele.
    [Theory]
    [InlineData("manual", 4, null, 2, false)]
    [InlineData("manual", 4, 3, 3, false)]
    [InlineData("manual", 4, 4, 4, false)]
    [InlineData("manual", 3, null, 2, false)]
    [InlineData("automatico", 3, null, 2, false)]
    [InlineData("automatico", 3, 3, 3, false)]
    [InlineData("automatico", 4, null, 2, false)]
    [InlineData("automatico", 4, 4, 4, false)]
    [InlineData("automatico", 5, 4, 4, true)]
    [InlineData("automatico", 5, 5, 5, false)]
    [InlineData("manual", 5, null, 2, true)]
    public void T26_EstagioAplicado_MatrizManualAutomatico(
        string modo, int diasAtrasoEstagio, int? confirmado,
        int aplicadoEsperado, bool aguardandoEsperado)
    {
        var prazos = new PrazosRegua(5, 14, 15, 15, 90);
        var diasAtraso = diasAtrasoEstagio switch
        {
            3 => 10,
            4 => 15,
            _ => 90,
        };
        var calculado = ReguaInadimplencia.Calcular(
            "ativo", [Titulo(Vencimento)], prazos,
            Vencimento.AddDays(diasAtraso));
        calculado.Estagio.Should().Be(diasAtrasoEstagio);

        var aplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, modo, confirmado,
            adiarEfeitoFimSemana: false,
            Vencimento.AddDays(diasAtraso));

        aplicado.Estagio.Should().Be(aplicadoEsperado);
        aplicado.AguardandoConfirmacao.Should().Be(aguardandoEsperado);
    }

    // E7: suspensão que começaria no sábado 26/12/2026 só vale
    // na segunda 28/12 com o adiamento ligado; desligado, vale
    // no sábado. Feriado de 25/12 também adia para 28/12.
    [Fact]
    public void E7_AdiamentoFimSemanaEFeriado_EfeitoNoProximoDiaUtil()
    {
        var prazos = new PrazosRegua(5, 14, 15, 15, 90);
        var vencimentoSabado = new DateTime(2026, 12, 11);
        var calculado = ReguaInadimplencia.Calcular(
            "ativo", [Titulo(vencimentoSabado)], prazos,
            new DateTime(2026, 12, 26));
        calculado.Estagio.Should().Be(4);

        // Aplicação do 4 já gravada pelo job (H2): o
        // adiamento E7 segura o efeito até o dia útil.
        var adiado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, "automatico", 4,
            adiarEfeitoFimSemana: true, new DateTime(2026, 12, 26));
        adiado.Estagio.Should().Be(3);
        adiado.EfeitoAdiadoAte.Should().Be(new DateTime(2026, 12, 28));

        // Restrito já gravado e suspensão calculada no
        // sábado: o restrito continua valendo e o efeito
        // adiado anuncia a segunda (H2/E7).
        var restritoGravado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, "manual", 3,
            adiarEfeitoFimSemana: true, new DateTime(2026, 12, 26));
        restritoGravado.Estagio.Should().Be(3);
        restritoGravado.EfeitoAdiadoAte
            .Should().Be(new DateTime(2026, 12, 28));

        var semAdiamento = EstagioAplicadoRegua.Calcular(
            calculado, prazos, "automatico", 4,
            adiarEfeitoFimSemana: false, new DateTime(2026, 12, 26));
        semAdiamento.Estagio.Should().Be(4);

        var vencimentoFeriado = new DateTime(2026, 12, 10);
        var calculadoFeriado = ReguaInadimplencia.Calcular(
            "ativo", [Titulo(vencimentoFeriado)], prazos,
            new DateTime(2026, 12, 25));
        var adiadoFeriado = EstagioAplicadoRegua.Calcular(
            calculadoFeriado, prazos, "automatico", 4,
            adiarEfeitoFimSemana: true, new DateTime(2026, 12, 25));
        adiadoFeriado.Estagio.Should().Be(3);
        adiadoFeriado.EfeitoAdiadoAte.Should()
            .Be(new DateTime(2026, 12, 28));
    }

    // F7 (Fase 3, tarefa 3.2): o aviso prévio do estágio
    // restritivo é tentado no último dia útil antes de ele
    // começar — sábado 08/03/2025 tenta na sexta 07/03,
    // segunda 10/03 também tenta na sexta 07/03, e feriado
    // nacional (25/12/2025, quinta) empurra para 24/12.
    // Corpus Christi 19/06/2025 (quinta) idem: 18/06.
    [Theory]
    [InlineData(2025, 3, 8, 2025, 3, 7)]    // sábado -> sexta
    [InlineData(2025, 3, 9, 2025, 3, 7)]    // domingo -> sexta
    [InlineData(2025, 3, 10, 2025, 3, 7)]   // segunda -> sexta
    [InlineData(2025, 3, 11, 2025, 3, 10)]  // terça -> segunda
    [InlineData(2025, 12, 26, 2025, 12, 24)] // 25/12 feriado
    [InlineData(2025, 6, 20, 2025, 6, 18)]  // Corpus Christi 19/06
    public void F7_DiaUtilAnteriorA_AntecipaFimDeSemanaEFeriado(
        int ano, int mes, int dia,
        int anoEsperado, int mesEsperado, int diaEsperado)
    {
        EstagioAplicadoRegua.DiaUtilAnteriorA(
                new DateTime(ano, mes, dia))
            .Should().Be(new DateTime(
                anoEsperado, mesEsperado, diaEsperado));
    }

    // E5/0.4: devolução proporcional ao não usado sobre o
    // principal pago; sem_devolucao devolve zero.
    [Fact]
    public void E5_DevolucaoProporcional_ContaExata()
    {
        var inicio = new DateTime(2026, 1, 1);
        var fim = new DateTime(2026, 7, 1);
        DevolucaoProporcional.CalcularCentavos(
                "proporcional", 54_000, inicio, fim,
                new DateTime(2026, 5, 30))
            .Should().Be(9_547);
        DevolucaoProporcional.CalcularCentavos(
                "sem_devolucao", 54_000, inicio, fim,
                new DateTime(2026, 5, 30))
            .Should().Be(0);
        DevolucaoProporcional.CalcularCentavos(
                "proporcional", 54_000, inicio, fim, fim)
            .Should().Be(0);
    }
}
