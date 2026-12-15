using System.Security.Cryptography;
using System.Text;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Baixa automática a partir do webhook com
/// PostgreSQL real e provedor dublê — CI nunca chama
/// o Mercado Pago nem movimenta dinheiro (Fase 4,
/// tarefa 4.5, issue #300; decisões G5/G6/G7 fechadas
/// por Carlos em 15/12/2026). Cobre T4.5.1 da spec.
///
/// Exemplo datado: mensal de 3 x R$ 90,00 =
/// R$ 270,00, contrato começando em 10/01/2025 com
/// 7 dias de teste (vigência inicial até 17/01/2025),
/// título vencendo em 10/01/2025 e cobrança Pix da
/// 4.3 no ambiente de teste. Pagamento exato baixa,
/// quita, estende 1 período (até 17/02/2025) e
/// reverte o estágio; R$ 269,90 e R$ 270,50 baixam e
/// quitam com a diferença na trilha (G5); R$ 268,99
/// não baixa e vai à fila. Estorno confirmado
/// reverte a baixa e recalcula vigência/estágio
/// (G6). Datas passadas e determinísticas;
/// credenciais falsas e óbvias.
/// </summary>
[Trait("Category", "Integration")]
public class BaixaAutomaticaPixTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly CredencialProvedorProtector _protetor =
        new(new EphemeralDataProtectionProvider());
    private bool _disposed;

    public BaixaAutomaticaPixTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_baixa_pix_{Guid.NewGuid():N}";
        _connectionString = ReplaceDatabase(baseConn, _testDatabase);
        new DatabaseMigrator(_connectionString).MigrateUp();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GC.SuppressFinalize(this);

        try
        {
            var adminConn = ReplaceDatabase(_connectionString, "postgres");
            using var conn = new NpgsqlConnection(adminConn);
            conn.Open();
            conn.Execute(
                $"DROP DATABASE IF EXISTS \"{_testDatabase}\" WITH (FORCE)");
        }
        catch
        {
            // Ignora falha no cleanup
        }
    }

    // T4.5.1 (exato) — pagamento confirmado baixa pelo
    // caminho da baixa manual: decomposição sobre a
    // fotografia, forma Pix automático, origem
    // automática e id da transação gravados, vigência
    // estendida em exatamente 1 período, estágio
    // revertido na leitura. Mesmo evento de novo e
    // evento novo da mesma transação: uma baixa só.
    [Fact]
    public async Task T451_Exato_BaixaQuitaEstendeEReverteEstagio_SemDuplicar()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var webhook = Webhook(provedor);

        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
        (await EstagioAsync(cenario)).Should().BeGreaterThan(0);

        var primeira = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-1", "segredo-falso"));
        primeira.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().ContainSingle();
        baixas[0].Tipo.Should().Be("baixa");
        baixas[0].ValorCentavos.Should().Be(27_000);
        baixas[0].FormaRecebimento.Should()
            .Be("pix_automatico");
        baixas[0].Origem.Should().Be("automatica");
        baixas[0].IdTransacaoProvedor.Should()
            .Be("transacao-falsa-1");
        baixas[0].DiferencaToleranciaCentavos.Should().Be(0);
        baixas[0].ValorJurosCentavos.Should().Be(0);
        baixas[0].ValorMultaCentavos.Should().Be(0);
        baixas[0].ValorPrincipalCentavos.Should().Be(27_000);

        var titulo = await TituloAsync(cenario);
        titulo.Status.Should().Be("baixado");
        titulo.SaldoCentavos.Should().Be(0);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
        (await EstagioAsync(cenario)).Should().Be(0);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("paga");
        Eventos(conn).Should().ContainSingle()
            .Which.Resultado.Should().Be("baixa_automatica");
        EventosTrilha(
            conn, cenario.ContratoId, "baixa_automatica")
            .Should().Be(1);
        TrilhaContem(
            conn, cenario.ContratoId, "baixa_automatica",
            "automática").Should().BeTrue();
        Fila(conn, cenario.Cobranca.Id).Should().BeEmpty();

        // Mesmo evento: duplicado sem consultar de novo.
        var repetida = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-1", "segredo-falso"));
        repetida.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Duplicado);
        provedor.ConsultarChamadas.Should().Be(1);

        // Evento novo, mesma transação: conciliação é
        // no-op, nenhuma segunda baixa.
        var outroEvento = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-2", "segredo-falso"));
        outroEvento.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();
        Eventos(conn).Should().Contain(e =>
            e.Resultado == "duplicado"
            && e.Motivo == "transacao_ja_baixada");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
    }

    // T4.5.1 (tolerância G5) — R$ 269,90 e R$ 270,50
    // numa cobrança de R$ 270,00 baixam e quitam: a
    // baixa registra o recebido de fato, a diferença
    // absorvida fica gravada e na trilha, o saldo
    // fecha sem resíduo nem crédito e a vigência
    // estende igual.
    [Theory]
    [InlineData(26_990, 10)]
    [InlineData(27_050, -50)]
    [InlineData(26_900, 100)]
    [InlineData(27_100, -100)]
    public async Task T451_ToleranciaAteUmReal_BaixaEQuitaComDiferenca(
        long valorPago, long diferencaEsperada)
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = valorPago;

        var resultado = await Webhook(provedor).ProcessarAsync(
            Notificacao(cenario, "evento-tol", "segredo-falso"));
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().ContainSingle();
        baixas[0].ValorCentavos.Should().Be(valorPago);
        baixas[0].DiferencaToleranciaCentavos.Should()
            .Be(diferencaEsperada);
        baixas[0].ValorPrincipalCentavos.Should().Be(27_000);
        var titulo = await TituloAsync(cenario);
        titulo.Status.Should().Be("baixado");
        titulo.SaldoCentavos.Should().Be(0);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
        TrilhaContem(
            conn, cenario.ContratoId, "baixa_automatica",
            "tolerância de R$ 1,00").Should().BeTrue();
        Fila(conn, cenario.Cobranca.Id).Should().BeEmpty();
    }

    // T4.5.1 (fora da tolerância) — R$ 268,99 numa
    // cobrança de R$ 270,00: diferença de R$ 1,01 não
    // baixa, não estende vigência e vai para a fila
    // com o motivo (G5). R$ 271,01 idem para mais.
    [Theory]
    [InlineData(26_899)]
    [InlineData(27_101)]
    public async Task T451_ForaDaTolerancia_NaoBaixaEVaiParaFila(
        long valorPago)
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = valorPago;

        var resultado = await Webhook(provedor).ProcessarAsync(
            Notificacao(cenario, "evento-div", "segredo-falso"));
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        Baixas(conn, cenario.Fatura.TituloId).Should().BeEmpty();
        var titulo = await TituloAsync(cenario);
        titulo.Status.Should().NotBe("baixado");
        titulo.SaldoCentavos.Should().Be(27_000);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("divergente");
        var fila = Fila(conn, cenario.Cobranca.Id);
        fila.Should().ContainSingle();
        fila[0].Motivo.Should().Be("valor_divergente");
        fila[0].Estado.Should().Be("pendente");
        fila[0].ValorEsperadoCentavos.Should().Be(27_000);
        fila[0].ValorPagoCentavos.Should().Be(valorPago);
        Eventos(conn).Should().ContainSingle()
            .Which.Resultado.Should()
            .Be("aguardando_conciliacao");
        EventosTrilha(
            conn, cenario.ContratoId,
            "divergencia_conciliacao").Should().Be(1);
    }

    // Decomposição exata sobre a composição fotografada
    // (E3): cobrança de R$ 277,20 = principal R$ 270,00
    // + multa R$ 5,40 + juros R$ 1,80 paga exata baixa
    // abatendo juros, multa e principal nessa ordem.
    [Fact]
    public async Task DecomposicaoFotografada_BaixaAbateJurosMultaPrincipal()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        conn.Execute(
            "UPDATE cobranca_pix SET valor_centavos = 27720, " +
            "valor_principal_centavos = 27000, " +
            "valor_multa_centavos = 540, " +
            "valor_juros_centavos = 180 WHERE id = @Id",
            new { Id = cenario.Cobranca.Id });
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorCobrancaConsulta = 27_720;
        provedor.ValorPagoConsulta = 27_720;

        var resultado = await Webhook(provedor).ProcessarAsync(
            Notificacao(cenario, "evento-enc", "segredo-falso"));
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().ContainSingle();
        baixas[0].ValorCentavos.Should().Be(27_720);
        baixas[0].ValorJurosCentavos.Should().Be(180);
        baixas[0].ValorMultaCentavos.Should().Be(540);
        baixas[0].ValorPrincipalCentavos.Should().Be(27_000);
        (await TituloAsync(cenario)).SaldoCentavos.Should().Be(0);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
    }

    // T4.5.1 (estorno G6) — estorno confirmado depois
    // da baixa reverte automaticamente: lançamento de
    // estorno espelhando a baixa, título reaberto,
    // vigência e estágio recalculados, item visível na
    // fila como já revertido. Repetir o estorno não
    // reverte duas vezes.
    [Fact]
    public async Task T451_EstornoConfirmado_ReverteBaixaEVigencia()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        var webhook = Webhook(provedor);
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        (await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-1", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));

        provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Estornada;
        var estorno = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-2", "segredo-falso"));
        estorno.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().HaveCount(2);
        baixas[1].Tipo.Should().Be("estorno");
        baixas[1].ValorCentavos.Should().Be(-27_000);
        baixas[1].EstornoDeId.Should().Be(baixas[0].Id);
        baixas[1].Origem.Should().Be("automatica");
        baixas[1].ValorPrincipalCentavos.Should().Be(27_000);
        var titulo = await TituloAsync(cenario);
        titulo.Status.Should().NotBe("baixado");
        titulo.SaldoCentavos.Should().Be(27_000);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
        (await EstagioAsync(cenario)).Should().BeGreaterThan(0);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("estornada");
        Eventos(conn).Should().Contain(e =>
            e.Resultado == "baixa_revertida_automatica");
        EventosTrilha(
            conn, cenario.ContratoId,
            "baixa_revertida_automatica").Should().Be(1);
        var fila = Fila(conn, cenario.Cobranca.Id);
        fila.Should().ContainSingle();
        fila[0].Motivo.Should().Be("estorno_confirmado");
        fila[0].Estado.Should()
            .Be("revertida_automaticamente");

        // Estorno repetido com evento novo: no-op.
        var repetido = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-3", "segredo-falso"));
        repetido.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().HaveCount(2);
        Fila(conn, cenario.Cobranca.Id)
            .Should().ContainSingle();
    }

    // Paga após cobrança cancelada/expirada aqui não
    // vira baixa direta (G1): fica na fila com o
    // motivo, estado da cobrança não muda.
    [Theory]
    [InlineData("cancelada")]
    [InlineData("expirada")]
    public async Task PagaAposEncerramento_VaiParaFilaSemBaixar(
        string estado)
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        conn.Execute(
            "UPDATE cobranca_pix SET estado = @Estado " +
            "WHERE id = @Id",
            new { Estado = estado, Id = cenario.Cobranca.Id });
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;

        var resultado = await Webhook(provedor).ProcessarAsync(
            Notificacao(cenario, "evento-enc2", "segredo-falso"));
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        Baixas(conn, cenario.Fatura.TituloId).Should().BeEmpty();
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be(estado);
        var fila = Fila(conn, cenario.Cobranca.Id);
        fila.Should().ContainSingle();
        fila[0].Motivo.Should().Be("paga_apos_encerramento");
        fila[0].Estado.Should().Be("pendente");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
    }

    // G7 — cobrança de teste paga depois que o
    // vendedor virou para produção nunca baixa título;
    // e cobrança de produção paga com o vendedor de
    // volta em teste também não. Nos dois casos, fila
    // com motivo ambiente_divergente.
    [Fact]
    public async Task AmbienteTrocado_NuncaBaixa_VaiParaFila()
    {
        using var conn = Abrir();

        var teste = await PrepararCobrancaAsync(conn);
        await SalvarETrocarAmbienteAsync(
            teste, AmbienteProvedor.Producao,
            "token-falso-producao", "segredo-producao");
        teste.Provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Paga;
        teste.Provedor.ValorPagoConsulta = 27_000;
        (await Webhook(teste.Provedor).ProcessarAsync(
            Notificacao(teste, "evento-amb1", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        Baixas(conn, teste.Fatura.TituloId).Should().BeEmpty();
        Fila(conn, teste.Cobranca.Id).Should().ContainSingle()
            .Which.Motivo.Should().Be("ambiente_divergente");

        var producao = await PrepararCobrancaAsync(
            conn, ambienteInicial: AmbienteProvedor.Producao);
        await SalvarETrocarAmbienteAsync(
            producao, AmbienteProvedor.Teste,
            "token-falso-teste-2", "segredo-teste-2");
        producao.Provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Paga;
        producao.Provedor.ValorPagoConsulta = 27_000;
        (await Webhook(producao.Provedor).ProcessarAsync(
            Notificacao(
                producao, "evento-amb2", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        Baixas(conn, producao.Fatura.TituloId)
            .Should().BeEmpty();
        Fila(conn, producao.Cobranca.Id)
            .Should().ContainSingle()
            .Which.Motivo.Should().Be("ambiente_divergente");
    }

    // Módulo desligado depois da cobrança criada: o
    // webhook válido registra, mas não baixa — o
    // pagamento espera na fila, sem sumir.
    [Fact]
    public async Task ModuloDesligado_RegistraSemBaixar_VaiParaFila()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = false " +
            "WHERE id = @Id",
            new { Id = cenario.Vendedor });
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;

        var resultado = await Webhook(provedor).ProcessarAsync(
            Notificacao(cenario, "evento-mod", "segredo-falso"));
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        Baixas(conn, cenario.Fatura.TituloId).Should().BeEmpty();
        Eventos(conn).Should().ContainSingle()
            .Which.Resultado.Should()
            .Be("aguardando_conciliacao");
        Fila(conn, cenario.Cobranca.Id).Should().ContainSingle()
            .Which.Motivo.Should()
            .Be("modulo_financeiro_desligado");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
    }

    // Título já baixado à mão antes do webhook (corrida
    // manual x Pix): o pagamento confirmado não baixa
    // de novo, vai para a fila como duplicidade a
    // resolver (G5).
    [Fact]
    public async Task TituloJaBaixadoManual_PixVaiParaFila()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var manual = await new RegistrarBaixaHandler(
                    new ContratoRepository(factory), uow)
                .HandleAsync(new RegistrarBaixaCommand(
                    cenario.Vendedor, null,
                    cenario.Fatura.TituloId,
                    new DateTime(2025, 1, 10), 27_000,
                    "pix_manual", null));
            manual.Should().BeOfType<
                RegistrarBaixaResult.Sucesso>();
        }

        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var resultado = await Webhook(provedor).ProcessarAsync(
            Notificacao(cenario, "evento-dup", "segredo-falso"));
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle()
            .Which.Origem.Should().Be("manual");
        Fila(conn, cenario.Cobranca.Id).Should().ContainSingle()
            .Which.Motivo.Should().Be("titulo_ja_baixado");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed record Cenario(
        Guid Vendedor,
        Guid ContratoId,
        Guid LicencaId,
        FaturaResult Fatura,
        LinhaCobrancaPix Cobranca,
        ProvedorFalso Provedor);

    public sealed record EventoLinha(
        string Resultado,
        string? Motivo);

    public sealed record FilaLinha(
        string Motivo,
        string Estado,
        long? ValorEsperadoCentavos,
        long? ValorPagoCentavos);

    private DbConnectionFactory Factory() => new(_connectionString);

    private WebhookProvedorService Webhook(ProvedorFalso provedor)
    {
        var factory = Factory();
        return new WebhookProvedorService(
            new ContratoRepository(factory),
            new CredencialProvedorRepository(factory),
            new EventoProvedorRepository(factory),
            _protetor, provedor,
            new ConciliacaoPixService(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory),
                new ConciliacaoPixRepository()),
            () => new UnitOfWork(factory),
            NullLogger<WebhookProvedorService>.Instance);
    }

    private CobrancaPixService Cobrancas(ProvedorFalso provedor)
    {
        var factory = Factory();
        return new CobrancaPixService(
            new ContratoRepository(factory),
            new CredencialProvedorRepository(factory),
            new CobrancaPixRepository(factory),
            _protetor, provedor,
            () => new UnitOfWork(factory),
            NullLogger<CobrancaPixService>.Instance);
    }

    private async Task<Cenario> PrepararCobrancaAsync(
        NpgsqlConnection conn,
        AmbienteProvedor ambienteInicial =
            AmbienteProvedor.Teste)
    {
        var vendedor = SemearVendedor(conn);
        var factory = Factory();
        var licencaId = SemearLicenca(conn, vendedor);
        Guid contratoId;
        using (var uow = new UnitOfWork(factory))
        {
            var handler = new CriarContratoHandler(
                new ContratoRepository(factory), uow);
            var resultado = await handler.HandleAsync(
                new CriarContratoCommand(
                    IdCliente: vendedor.Cliente,
                    IdUsuario: null,
                    LicencaId: licencaId,
                    Tipo: "assinatura",
                    Periodicidade: "mensal",
                    DataInicio: new DateTime(2025, 1, 10),
                    DiaVencimento: 10,
                    PeriodoTesteDias: 7,
                    TipoContagem: "usuario",
                    QuantidadeContratada: 3,
                    PrecoUnitarioCentavos: 9_000,
                    DescontoPercentual: 0,
                    NumeroParcelas: null,
                    ReferenciaFiscal: null,
                    GerarPrimeiroTituloAutomatico: true,
                    PoliticaPosQuitacao: "fim_vigencia_anterior",
                    RegraAmpliacao: "proximo_titulo",
                    RegraTransferencia: "transferencia_gratuita",
                    PoliticaDevolucao: "proporcional",
                    Regua: null));
            contratoId = resultado.Should()
                .BeOfType<CriarContratoResult.Sucesso>()
                .Subject.Contrato.Id;
        }

        var faturas = await new ListarFaturasHandler(
                new ContratoRepository(factory))
            .HandleAsync(vendedor.Cliente, null, null, null, 1, 100);
        var fatura = faturas.Should()
            .BeOfType<ListarFaturasResult.Sucesso>()
            .Subject.Pagina.Itens.Should()
            .ContainSingle().Subject;

        var provedor = new ProvedorFalso();
        var cenarioParcial = new Cenario(
            vendedor.Cliente, contratoId, licencaId,
            fatura, null!, provedor);
        await SalvarETrocarAmbienteAsync(
            cenarioParcial, ambienteInicial,
            "token-falso", "segredo-falso");

        var cobranca = await Cobrancas(provedor).GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        cobranca.Should().NotBeNull();
        provedor.ReferenciaConsulta = cobranca!.Referencia;
        return cenarioParcial with { Cobranca = cobranca };
    }

    private async Task SalvarETrocarAmbienteAsync(
        Cenario cenario, AmbienteProvedor ambiente,
        string token, string segredo)
    {
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var salva = await new SalvarCredencialProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    _protetor, cenario.Provedor, uow)
                .HandleAsync(
                    cenario.Vendedor, null, ambiente,
                    token, segredo);
            salva.Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>();
        }
        using (var uow = new UnitOfWork(factory))
        {
            var troca = await new TrocarAmbienteProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    uow)
                .HandleAsync(cenario.Vendedor, null, ambiente);
            troca.Should().BeOfType<
                TrocarAmbienteProvedorResult.Sucesso>();
        }
    }

    private async Task<TituloResult> TituloAsync(Cenario cenario)
    {
        var titulo = await new ContratoRepository(Factory())
            .BuscarTituloDoVendedorAsync(
                cenario.Vendedor, cenario.Fatura.TituloId);
        titulo.Should().NotBeNull();
        return titulo!;
    }

    private async Task<int> EstagioAsync(Cenario cenario)
    {
        var resultado = await new ObterReguaContratoHandler(
                new ContratoRepository(Factory()))
            .HandleAsync(
                cenario.Vendedor, cenario.ContratoId,
                new DateTime(2025, 4, 10));
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>()
            .Subject.Regua.Estagio;
    }

    private static NotificacaoWebhookProvedor Notificacao(
        Cenario cenario, string idEvento, string segredo) =>
        new(
            "mercado_pago", idEvento,
            cenario.Cobranca.IdProvedor, "orders",
            "req-" + idEvento,
            Assinar(segredo,
                cenario.Cobranca.IdProvedor!,
                "req-" + idEvento));

    // Assinatura HMAC-SHA256 do manifesto do provedor,
    // igual à que a camada da 4.1 valida.
    private static string Assinar(
        string segredo, string idRecurso, string idRequisicao)
    {
        const string ts = "1738000000";
        var manifesto =
            $"id:{idRecurso};request-id:{idRequisicao};ts:{ts};";
        using var hmac = new HMACSHA256(
            Encoding.UTF8.GetBytes(segredo));
        var assinatura = Convert.ToHexString(
            hmac.ComputeHash(
                Encoding.UTF8.GetBytes(manifesto)))
            .ToLowerInvariant();
        return $"ts={ts},v1={assinatura}";
    }

    private static List<BaixaResult> Baixas(
        NpgsqlConnection conn, Guid tituloId) =>
        conn.Query<BaixaResult>(
            @"SELECT b.id AS ""Id"",
                     b.titulo_id AS ""TituloId"",
                     t.contrato_id AS ""ContratoId"",
                     b.tipo AS ""Tipo"",
                     b.valor_centavos AS ""ValorCentavos"",
                     b.data_baixa::timestamp AS ""DataBaixa"",
                     b.forma_recebimento AS ""FormaRecebimento"",
                     b.origem AS ""Origem"",
                     b.observacao AS ""Observacao"",
                     b.registrado_por AS ""RegistradoPor"",
                     b.estorno_de_id AS ""EstornoDeId"",
                     b.criado_em AS ""CriadoEm"",
                     b.valor_juros_centavos AS ""ValorJurosCentavos"",
                     b.valor_multa_centavos AS ""ValorMultaCentavos"",
                     b.valor_principal_centavos AS ""ValorPrincipalCentavos"",
                     b.id_transacao_provedor AS ""IdTransacaoProvedor"",
                     b.diferenca_tolerancia_centavos AS ""DiferencaToleranciaCentavos""
              FROM baixa b
              JOIN titulo t ON t.id = b.titulo_id
              WHERE b.titulo_id = @Id
              ORDER BY b.criado_em,
                     CASE WHEN b.tipo = 'baixa' THEN 0 ELSE 1 END,
                     b.id",
            new { Id = tituloId }).AsList();

    private static List<EventoLinha> Eventos(
        NpgsqlConnection conn) =>
        conn.Query<EventoLinha>(
            @"SELECT resultado AS Resultado,
                     motivo AS Motivo
              FROM evento_provedor
              ORDER BY recebido_em, id").AsList();

    private static List<FilaLinha> Fila(
        NpgsqlConnection conn, Guid cobrancaId) =>
        conn.Query<FilaLinha>(
            @"SELECT motivo AS Motivo,
                     estado AS Estado,
                     valor_esperado_centavos AS ValorEsperadoCentavos,
                     valor_pago_centavos AS ValorPagoCentavos
              FROM fila_conciliacao
              WHERE cobranca_pix_id = @Id
              ORDER BY criado_em, id",
            new { Id = cobrancaId }).AsList();

    private static string EstadoCobranca(
        NpgsqlConnection conn, Guid cobrancaId) =>
        conn.QuerySingle<string>(
            "SELECT estado FROM cobranca_pix WHERE id = @Id",
            new { Id = cobrancaId });

    private static DateTime VigenciaFim(
        NpgsqlConnection conn, Guid licencaId) =>
        conn.QuerySingle<DateTime>(
            "SELECT data_fim FROM licenca_periodo " +
            "WHERE licenca_id = @Id",
            new { Id = licencaId });

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo",
            new { Id = contratoId, Tipo = tipo });

    private static bool TrilhaContem(
        NpgsqlConnection conn, Guid contratoId,
        string tipo, string trecho) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo
                AND (descricao LIKE @Trecho
                     OR dados_depois::text LIKE @Trecho)",
            new
            {
                Id = contratoId,
                Tipo = tipo,
                Trecho = "%" + trecho + "%",
            }) > 0;

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 2, @Doc, @Email, true)",
            new
            {
                Id = cliente,
                Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 2, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO aplicacao (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPeriodo });

        return new VendedorSemeado(cliente, clienteFinal, aplicacao);
    }

    private static Guid SemearLicenca(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 2, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });

        var licenca = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO licenca (id, id_cliente, id_cliente_final, id_aplicativo)
              VALUES (@Id, @Cliente, @ClienteFinal, @Aplicacao)",
            new
            {
                Id = licenca, Cliente = vendedor.Cliente,
                ClienteFinal = clienteFinal,
                Aplicacao = vendedor.Aplicacao,
            });
        return licenca;
    }

    private NpgsqlConnection Abrir()
    {
        var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static string ReplaceDatabase(
        string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = newDatabase,
        };
        return builder.ConnectionString;
    }

    /// <summary>
    /// Dublê fiel à porta do provedor: cria a
    /// cobrança da 4.3, valida a assinatura HMAC de
    /// verdade e consulta devolvendo o estado
    /// configurado. Nenhuma chamada real.
    /// </summary>
    private sealed class ProvedorFalso : IProvedorPix
    {
        public int ConsultarChamadas { get; private set; }
        public EstadoCobrancaProvedor EstadoConsulta { get; set; }
            = EstadoCobrancaProvedor.Pendente;
        public long ValorCobrancaConsulta { get; set; } = 27_000;
        public long? ValorPagoConsulta { get; set; }
        public string ReferenciaConsulta { get; set; }
            = string.Empty;

        public string Nome => "mercado_pago";

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CriarCobrancaAsync(
                CredencialProvedor credencial,
                NovaCobrancaPix cobranca,
                CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    "ordem-falsa-" + cobranca.Referencia,
                    cobranca.Referencia,
                    EstadoCobrancaProvedor.Pendente,
                    cobranca.ValorCentavos,
                    null,
                    "00020126580014br.gov.bcb.pix0136" +
                    cobranca.Referencia,
                    null, null,
                    cobranca.ValidadeAte,
                    "created", "created")));

        public Task<ResultadoProvedor<CobrancaProvedor>>
            ConsultarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default)
        {
            ConsultarChamadas++;
            return Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor,
                    ReferenciaConsulta,
                    EstadoConsulta,
                    ValorCobrancaConsulta,
                    ValorPagoConsulta,
                    null, null,
                    ValorPagoConsulta is null
                        ? null
                        : "transacao-falsa-1",
                    null,
                    EstadoConsulta.ToString(),
                    EstadoConsulta.ToString())));
        }

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CancelarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor, string.Empty,
                    EstadoCobrancaProvedor.Cancelada,
                    0, null, null, null, null, null,
                    "cancelled", "cancelled")));

        public Task<ResultadoProvedor<bool>> TestarConexaoAsync(
            CredencialProvedor credencial,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoProvedor.Ok(true));

        public bool ValidarAssinaturaWebhook(
            string segredoWebhook, string idRecurso,
            string? idRequisicao,
            string? cabecalhoAssinatura)
        {
            if (string.IsNullOrWhiteSpace(cabecalhoAssinatura)
                || string.IsNullOrWhiteSpace(idRequisicao))
                return false;
            var esperado = Assinar(
                segredoWebhook, idRecurso, idRequisicao);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(esperado),
                Encoding.UTF8.GetBytes(cabecalhoAssinatura));
        }
    }
}
