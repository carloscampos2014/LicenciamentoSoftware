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
/// Webhook do provedor Pix com PostgreSQL real e
/// provedor dublê — CI nunca chama o Mercado Pago
/// nem movimenta dinheiro (Fase 4, tarefa 4.4,
/// issue #299; decisão G4 fechada em 15/12/2026).
/// Cobre T4.4.1 da spec: mesmo evento 2 vezes grava
/// um registro e produz um efeito só — desde a 4.5 o
/// efeito é a baixa automática, uma só; assinatura
/// inválida é rejeitada e
/// registrada sem efeito e sem bloquear a entrega
/// legítima; valor e estado vêm da consulta ao
/// provedor, nunca do corpo da notificação.
///
/// Exemplo datado: mensal de 3 x R$ 90,00 =
/// R$ 270,00, título vencendo em 10/01/2025,
/// cobrança Pix criada pela 4.3 e webhook de
/// pagamento confirmado pelo provedor. Datas
/// passadas e determinísticas; credenciais falsas
/// e óbvias, assinatura HMAC de verdade sobre o
/// manifesto do provedor.
/// </summary>
[Trait("Category", "Integration")]
public class WebhookProvedorTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly CredencialProvedorProtector _protetor =
        new(new EphemeralDataProtectionProvider());
    private bool _disposed;

    public WebhookProvedorTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_webhook_pix_{Guid.NewGuid():N}";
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

    // T4.4.1 — webhook válido de pagamento: evento
    // registrado com o valor da consulta ao provedor,
    // cobrança paga e baixa automática da 4.5 na
    // mesma transação, último webhook marcado. O
    // mesmo evento de novo é duplicado: um registro,
    // uma baixa, nenhuma consulta nova.
    [Fact]
    public async Task T441_ValidoDuasVezes_UmEventoUmaBaixa()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var webhook = Webhook(provedor);
        var notificacao = Notificacao(
            cenario, "evento-1", "segredo-falso");

        var primeira = await webhook.ProcessarAsync(notificacao);
        primeira.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var segunda = await webhook.ProcessarAsync(notificacao);
        segunda.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Duplicado);

        provedor.ConsultarChamadas.Should().Be(1);
        var eventos = Eventos(conn);
        eventos.Should().ContainSingle();
        eventos[0].AssinaturaValida.Should().BeTrue();
        eventos[0].Resultado.Should()
            .Be("baixa_automatica");
        eventos[0].ValorPagoCentavos.Should().Be(27_000);
        eventos[0].IdTransacaoProvedor.Should()
            .Be("transacao-falsa-1");
        eventos[0].IdCliente.Should().Be(cenario.Vendedor);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("paga");
        EventosTrilha(
            conn, cenario.ContratoId,
            "webhook_provedor_recebido").Should().Be(1);
        UltimoWebhook(conn, cenario.Vendedor)
            .Should().NotBeNull();
        // Baixa automática (4.5): uma só, mesmo com o
        // evento entregue duas vezes.
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM baixa WHERE titulo_id = @Id",
            new { Id = cenario.Fatura.TituloId })
            .Should().Be(1);
    }

    // Assinatura inválida: rejeitada, registrada,
    // nenhum efeito, provedor nem consultado — e a
    // entrega legítima do mesmo evento depois entra,
    // porque a forjada não consumiu a chave.
    [Fact]
    public async Task AssinaturaInvalida_RejeitadaRegistrada_LegitimaDepoisEntra()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var webhook = Webhook(provedor);

        var forjada = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-2", "segredo-errado"));
        forjada.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Rejeitado);
        provedor.ConsultarChamadas.Should().Be(0);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("pendente");
        UltimoWebhook(conn, cenario.Vendedor).Should().BeNull();
        EventosTrilha(
            conn, cenario.ContratoId,
            "webhook_provedor_rejeitado").Should().Be(1);

        var legitima = await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-2", "segredo-falso"));
        legitima.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("paga");

        var eventos = Eventos(conn);
        eventos.Should().HaveCount(2);
        eventos.Should().Contain(e =>
            !e.AssinaturaValida
            && e.Resultado == "rejeitado"
            && e.Motivo == "assinatura_invalida");
        eventos.Should().Contain(e =>
            e.AssinaturaValida
            && e.Resultado == "baixa_automatica");
    }

    // Recurso desconhecido e notificação sem recurso:
    // rejeitados e registrados, sem dono, sem trilha
    // de vendedor e sem consultar o provedor.
    [Fact]
    public async Task DesconhecidaESemRecurso_RejeitadasRegistradas()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        var webhook = Webhook(provedor);

        var desconhecida = await webhook.ProcessarAsync(
            new NotificacaoWebhookProvedor(
                "mercado_pago", "evento-3",
                "ordem-que-nao-existe", "orders",
                "req-3",
                Assinar("segredo-falso",
                    "ordem-que-nao-existe", "req-3")));
        desconhecida.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Rejeitado);

        var semRecurso = await webhook.ProcessarAsync(
            new NotificacaoWebhookProvedor(
                "mercado_pago", "evento-4", null, "orders",
                "req-4", "ts=1,v1=abc"));
        semRecurso.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Rejeitado);

        provedor.ConsultarChamadas.Should().Be(0);
        var eventos = Eventos(conn);
        eventos.Should().HaveCount(2);
        eventos.Should().OnlyContain(e =>
            !e.AssinaturaValida
            && e.Resultado == "rejeitado"
            && e.IdCliente == null);
        eventos.Select(e => e.Motivo).Should().BeEquivalentTo(
            ["cobranca_desconhecida",
             "notificacao_sem_recurso"]);
        EventosTrilha(
            conn, cenario.ContratoId,
            "webhook_provedor_rejeitado").Should().Be(0);
    }

    // Consulta ao provedor falhando: evento válido
    // registrado como consulta_falhou, nenhum efeito,
    // e a reentrega do mesmo evento conclui sobre o
    // mesmo registro — um evento só no fim.
    [Fact]
    public async Task ConsultaFalha_ReentregaConcluiNoMesmoEvento()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.FalharConsulta = true;
        var webhook = Webhook(provedor);
        var notificacao = Notificacao(
            cenario, "evento-5", "segredo-falso");

        var primeira = await webhook.ProcessarAsync(notificacao);
        primeira.Resultado.Should()
            .Be(ResultadoWebhookProvedor.ConsultaFalhou);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("pendente");
        Eventos(conn).Should().ContainSingle()
            .Which.Resultado.Should().Be("consulta_falhou");

        provedor.FalharConsulta = false;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var segunda = await webhook.ProcessarAsync(notificacao);
        segunda.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("paga");
        Eventos(conn).Should().ContainSingle()
            .Which.Resultado.Should()
            .Be("baixa_automatica");
    }

    // Fora de ordem não regride: depois de paga, um
    // evento de pendente/expirada registra sem mudar
    // o estado. Paga sobre cobrança já expirada fica
    // aguardando a conciliação, sem virar paga aqui.
    [Fact]
    public async Task ForaDeOrdem_NaoRegride_PagaAposExpiradaAguarda()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        var webhook = Webhook(provedor);

        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        (await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-6", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Pendente;
        provedor.ValorPagoConsulta = null;
        (await webhook.ProcessarAsync(
            Notificacao(cenario, "evento-7", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("paga");

        // Segunda cobrança expirada aqui, paga no
        // provedor: registra e aguarda a conciliação.
        var outro = await PrepararCobrancaAsync(conn);
        conn.Execute(
            "UPDATE cobranca_pix SET estado = 'expirada' " +
            "WHERE id = @Id",
            new { Id = outro.Cobranca.Id });
        outro.Provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Paga;
        outro.Provedor.ValorPagoConsulta = 27_000;
        (await Webhook(outro.Provedor).ProcessarAsync(
            Notificacao(outro, "evento-8", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        EstadoCobranca(conn, outro.Cobranca.Id)
            .Should().Be("expirada");
        Eventos(conn).Should().Contain(e =>
            e.Resultado == "aguardando_conciliacao"
            && e.Motivo == "paga_apos_encerramento");
    }

    // Isolamento: duas cobranças com o mesmo id no
    // provedor (vendedores diferentes, segredos
    // diferentes) — a assinatura escolhe a dona e a
    // outra não é tocada.
    [Fact]
    public async Task MesmoIdProvedor_AssinaturaEscolheADona()
    {
        using var conn = Abrir();
        var um = await PrepararCobrancaAsync(
            conn, segredo: "segredo-vendedor-um");
        var dois = await PrepararCobrancaAsync(
            conn, segredo: "segredo-vendedor-dois");
        conn.Execute(
            "UPDATE cobranca_pix SET id_provedor = @Id " +
            "WHERE id = @Cobranca",
            new
            {
                Id = um.Cobranca.IdProvedor,
                Cobranca = dois.Cobranca.Id,
            });

        var provedor = new ProvedorFalso
        {
            EstadoConsulta = EstadoCobrancaProvedor.Paga,
            ValorPagoConsulta = 27_000,
            ReferenciaConsulta = dois.Cobranca.Referencia,
        };
        var notificacao = new NotificacaoWebhookProvedor(
            "mercado_pago", "evento-9",
            um.Cobranca.IdProvedor, "orders", "req-9",
            Assinar("segredo-vendedor-dois",
                um.Cobranca.IdProvedor!, "req-9"));

        var resultado = await Webhook(provedor)
            .ProcessarAsync(notificacao);
        resultado.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        EstadoCobranca(conn, dois.Cobranca.Id)
            .Should().Be("paga");
        EstadoCobranca(conn, um.Cobranca.Id)
            .Should().Be("pendente");
        Eventos(conn).Should().ContainSingle()
            .Which.IdCliente.Should().Be(dois.Vendedor);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed record Cenario(
        Guid Vendedor,
        Guid ContratoId,
        FaturaResult Fatura,
        LinhaCobrancaPix Cobranca,
        ProvedorFalso Provedor);

    public sealed record EventoLinha(
        bool AssinaturaValida,
        string Resultado,
        string? Motivo,
        Guid? IdCliente,
        long? ValorPagoCentavos,
        string? IdTransacaoProvedor);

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
        NpgsqlConnection conn, string segredo = "segredo-falso")
    {
        var vendedor = SemearVendedor(conn);
        var factory = Factory();
        Guid contratoId;
        using (var uow = new UnitOfWork(factory))
        {
            var handler = new CriarContratoHandler(
                new ContratoRepository(factory), uow);
            var resultado = await handler.HandleAsync(
                new CriarContratoCommand(
                    IdCliente: vendedor.Cliente,
                    IdUsuario: null,
                    LicencaId: SemearLicenca(conn, vendedor),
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
        using (var uow = new UnitOfWork(factory))
        {
            var salva = await new SalvarCredencialProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    _protetor, provedor, uow)
                .HandleAsync(
                    vendedor.Cliente, null,
                    AmbienteProvedor.Teste,
                    "token-falso-teste", segredo);
            salva.Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>();
        }
        using (var uow = new UnitOfWork(factory))
        {
            var troca = await new TrocarAmbienteProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    uow)
                .HandleAsync(
                    vendedor.Cliente, null,
                    AmbienteProvedor.Teste);
            troca.Should().BeOfType<
                TrocarAmbienteProvedorResult.Sucesso>();
        }

        var cobranca = await Cobrancas(provedor).GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        cobranca.Should().NotBeNull();
        provedor.ReferenciaConsulta = cobranca!.Referencia;
        return new Cenario(
            vendedor.Cliente, contratoId, fatura,
            cobranca, provedor);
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

    private static List<EventoLinha> Eventos(
        NpgsqlConnection conn) =>
        conn.Query<EventoLinha>(
            @"SELECT assinatura_valida AS AssinaturaValida,
                     resultado AS Resultado,
                     motivo AS Motivo,
                     id_cliente AS IdCliente,
                     valor_pago_centavos AS ValorPagoCentavos,
                     id_transacao_provedor AS IdTransacaoProvedor
              FROM evento_provedor
              ORDER BY recebido_em, id").AsList();

    private static string EstadoCobranca(
        NpgsqlConnection conn, Guid cobrancaId) =>
        conn.QuerySingle<string>(
            "SELECT estado FROM cobranca_pix WHERE id = @Id",
            new { Id = cobrancaId });

    private static DateTime? UltimoWebhook(
        NpgsqlConnection conn, Guid vendedor) =>
        conn.QuerySingle<DateTime?>(
            "SELECT ultimo_webhook_provedor_em FROM cliente " +
            "WHERE id = @Id",
            new { Id = vendedor });

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo",
            new { Id = contratoId, Tipo = tipo });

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
        public bool FalharConsulta { get; set; }
        public EstadoCobrancaProvedor EstadoConsulta { get; set; }
            = EstadoCobrancaProvedor.Pendente;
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
            if (FalharConsulta)
            {
                return Task.FromResult(
                    ResultadoProvedor.Falha<CobrancaProvedor>(
                        new ErroProvedor(
                            TipoErroProvedor.ProvedorIndisponivel,
                            "Provedor fora do ar (teste).",
                            503, null)));
            }
            return Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor,
                    ReferenciaConsulta,
                    EstadoConsulta,
                    27_000,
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
