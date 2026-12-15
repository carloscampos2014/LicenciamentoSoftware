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
/// Conferência periódica com o provedor com
/// PostgreSQL real e provedor dublê — CI nunca chama
/// o Mercado Pago nem movimenta dinheiro (Fase 4,
/// tarefa 4.6, issue #301; decisão G4 fechada por
/// Carlos em 15/12/2026). Cobre T4.6.1 da spec.
///
/// Exemplo datado: mensal de 3 x R$ 90,00 =
/// R$ 270,00, contrato começando em 10/01/2025 com
/// 7 dias de teste (vigência inicial até 17/01/2025),
/// título vencendo em 10/01/2025 e cobrança Pix da
/// 4.3 no ambiente de teste. Pagamento feito com o
/// webhook desligado é conciliado pela conferência
/// do dia 11/01/2025, sem baixa duplicada; falha de
/// um vendedor não bloqueia os outros. Datas
/// passadas e determinísticas; credenciais falsas.
/// </summary>
[Trait("Category", "Integration")]
public class ConferenciaProvedorTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Rodada =
        new(2025, 1, 11);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly CredencialProvedorProtector _protetor =
        new(new EphemeralDataProtectionProvider());
    private bool _disposed;

    public ConferenciaProvedorTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_conferencia_{Guid.NewGuid():N}";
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

    // T4.6.1 (issue #301) — pagamento feito com o
    // webhook desligado: a conferência encontra a
    // cobrança paga, baixa pelo mesmo caminho da 4.5,
    // estende a vigência em 1 período e registra o
    // evento como conferência. Rodar de novo e o
    // webhook chegar depois: uma baixa só.
    [Fact]
    public async Task T461_SemWebhook_ConferenciaBaixa_SemDuplicar()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);
        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);

        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));

        var rodada = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        rodada.Candidatas.Should().Be(1);
        rodada.Consultadas.Should().Be(1);
        rodada.Baixas.Should().Be(1);
        rodada.Falhas.Should().Be(0);

        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().ContainSingle();
        baixas[0].ValorCentavos.Should().Be(27_000);
        baixas[0].FormaRecebimento.Should()
            .Be("pix_automatico");
        baixas[0].Origem.Should().Be("automatica");
        (await TituloAsync(cenario)).Status
            .Should().Be("baixado");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("paga");
        Eventos(conn).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(
                new EventoLinha(
                    "conferencia_periodica",
                    "baixa_automatica", null));
        EventosTrilha(
            conn, cenario.ContratoId,
            "conferencia_provedor").Should().Be(1);
        Fila(conn, cenario.Cobranca.Id).Should().BeEmpty();

        // Rodada de novo: a paga entra na janela de
        // estorno, consulta e não baixa de novo.
        var repetida = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        repetida.Baixas.Should().Be(0);
        repetida.SemPagamento.Should().Be(1);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));

        // Webhook atrasado da mesma transação: aceito,
        // sem segunda baixa.
        var webhook = await Webhook(provedor)
            .ProcessarAsync(Notificacao(
                cenario, "evento-atrasado",
                "segredo-falso"));
        webhook.Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();
    }

    // T4.6.1 (consulta falhou) — webhook válido cuja
    // consulta ao provedor falhou não baixa nada; a
    // conferência seguinte retenta e baixa.
    [Fact]
    public async Task T461_ConsultaDoWebhookFalhou_ConferenciaRetentaEBaixa()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);
        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);
        provedor.TokensQueFalham.Add("token-falso");

        var webhook = await Webhook(provedor)
            .ProcessarAsync(Notificacao(
                cenario, "evento-1", "segredo-falso"));
        webhook.Resultado.Should()
            .Be(ResultadoWebhookProvedor.ConsultaFalhou);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();
        Eventos(conn).Should().Contain(e =>
            e.Resultado == "consulta_falhou");

        provedor.TokensQueFalham.Clear();
        var rodada = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        rodada.Baixas.Should().Be(1);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
    }

    // T4.6.1 (isolamento) — provedor fora do ar para
    // um vendedor não bloqueia o outro: o segundo
    // baixa na mesma rodada e o primeiro baixa na
    // rodada seguinte, quando o provedor volta.
    [Fact]
    public async Task T461_FalhaDeUmVendedor_NaoBloqueiaOOutro()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var a = await PrepararCobrancaAsync(
            conn, provedor, "token-a");
        var b = await PrepararCobrancaAsync(
            conn, provedor, "token-b");
        provedor.Definir(
            a.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);
        provedor.Definir(
            b.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);
        provedor.TokensQueFalham.Add("token-a");

        var rodada = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        rodada.Candidatas.Should().Be(2);
        rodada.Baixas.Should().Be(1);
        rodada.Falhas.Should().Be(1);
        Baixas(conn, a.Fatura.TituloId).Should().BeEmpty();
        EstadoCobranca(conn, a.Cobranca.Id)
            .Should().Be("pendente");
        Baixas(conn, b.Fatura.TituloId)
            .Should().ContainSingle();
        Eventos(conn).Should().Contain(e =>
            e.Tipo == "conferencia_periodica"
            && e.Resultado == "consulta_falhou");

        provedor.TokensQueFalham.Clear();
        var segunda = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        segunda.Baixas.Should().Be(1);
        Baixas(conn, a.Fatura.TituloId)
            .Should().ContainSingle();
    }

    // T4.6.1 (estorno G6) — baixa pelo webhook e
    // estorno confirmado depois, sem webhook do
    // estorno: a conferência detecta na janela de 90
    // dias e reverte a baixa automaticamente.
    [Fact]
    public async Task T461_EstornoSemWebhook_ConferenciaReverteBaixa()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);
        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);
        (await Webhook(provedor).ProcessarAsync(
                Notificacao(
                    cenario, "evento-pago",
                    "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));

        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Estornada, 27_000);
        var rodada = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        rodada.Reversoes.Should().Be(1);
        rodada.Baixas.Should().Be(0);

        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().HaveCount(2);
        baixas[1].Tipo.Should().Be("estorno");
        baixas[1].ValorCentavos.Should().Be(-27_000);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("estornada");
        var fila = Fila(conn, cenario.Cobranca.Id);
        fila.Should().ContainSingle();
        fila[0].Motivo.Should().Be("estorno_confirmado");
        fila[0].Estado.Should()
            .Be("revertida_automaticamente");
    }

    // T4.6.1 (expirada) — vencida sem pagamento, o
    // provedor confirma expirada e a conferência
    // marca como tal, sem reemissão (G1). Pagamento
    // que aparece depois do encerramento não baixa
    // direto: vai para a fila uma vez só.
    [Fact]
    public async Task T461_ExpiradaSemPagamento_MarcaExpirada_PagaDepoisVaiParaFila()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);
        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Expirada, null);

        var rodada = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        rodada.Encerradas.Should().Be(1);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("expirada");
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();

        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);
        var segunda = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        segunda.Fila.Should().Be(1);
        segunda.Baixas.Should().Be(0);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();
        var fila = Fila(conn, cenario.Cobranca.Id);
        fila.Should().ContainSingle();
        fila[0].Motivo.Should()
            .Be("paga_apos_encerramento");

        // Fato já na fila: não consulta de novo.
        var terceira = await Conferencia(provedor)
            .ExecutarAsync(Rodada);
        terceira.Candidatas.Should().Be(0);
        Fila(conn, cenario.Cobranca.Id)
            .Should().ContainSingle();
    }

    // T4.6.1 (pendente) — cobrança aberta ainda não
    // paga segue pendente; o evento fica gravado e a
    // trilha do título não ganha ruído diário.
    [Fact]
    public async Task T461_PendenteSemPagamento_SeguePendenteSemTrilha()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);

        var rodada = await Conferencia(provedor)
            .ExecutarAsync(new DateTime(2025, 1, 9));
        rodada.SemPagamento.Should().Be(1);
        rodada.Baixas.Should().Be(0);
        EstadoCobranca(conn, cenario.Cobranca.Id)
            .Should().Be("pendente");
        Eventos(conn).Should().ContainSingle()
            .Which.Resultado.Should()
            .Be("sem_pagamento");
        EventosTrilha(
            conn, cenario.ContratoId,
            "conferencia_provedor").Should().Be(0);
    }

    // T4.6.1 (consultar agora) — botão do vendedor
    // força a consulta e baixa na hora, com trilha de
    // consulta manual; fatura de outro vendedor não
    // aparece.
    [Fact]
    public async Task T461_ConsultarAgora_BaixaNaHora_OutroVendedorNaoVe()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);
        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 27_000);
        var conferencia = Conferencia(provedor);

        var outro = await conferencia.ConsultarAgoraAsync(
            Guid.NewGuid(), null, cenario.Fatura.Id);
        outro.Should().BeOfType<
            ConsultarCobrancaPixResult.NaoEncontrada>();
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();

        var resultado = await conferencia
            .ConsultarAgoraAsync(
                cenario.Vendedor, null, cenario.Fatura.Id);
        var sucesso = resultado.Should().BeOfType<
            ConsultarCobrancaPixResult.Sucesso>().Subject;
        sucesso.EstadoCobranca.Should().Be("paga");
        sucesso.Resultado.Should().Be("baixa_automatica");
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
        Eventos(conn).Should().ContainSingle()
            .Which.Tipo.Should().Be("consulta_manual");
        EventosTrilha(
            conn, cenario.ContratoId,
            "conferencia_provedor").Should().Be(1);
        TrilhaContem(
            conn, cenario.ContratoId,
            "conferencia_provedor", "Consulta manual")
            .Should().BeTrue();
    }

    // T4.6.1 (consultar agora divergente) — valor
    // fora da tolerância de R$ 1,00 (G5) não baixa
    // nem pelo botão: vai para a fila com o motivo.
    [Fact]
    public async Task T461_ConsultarAgora_DivergenteVaiParaFila()
    {
        using var conn = Abrir();
        var provedor = new ProvedorFalso();
        var cenario = await PrepararCobrancaAsync(
            conn, provedor);
        provedor.Definir(
            cenario.Cobranca.Referencia,
            EstadoCobrancaProvedor.Paga, 26_899);

        var resultado = await Conferencia(provedor)
            .ConsultarAgoraAsync(
                cenario.Vendedor, null, cenario.Fatura.Id);
        var sucesso = resultado.Should().BeOfType<
            ConsultarCobrancaPixResult.Sucesso>().Subject;
        sucesso.EstadoCobranca.Should().Be("divergente");
        sucesso.Resultado.Should()
            .Be("aguardando_conciliacao");
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();
        var fila = Fila(conn, cenario.Cobranca.Id);
        fila.Should().ContainSingle();
        fila[0].Motivo.Should().Be("valor_divergente");
        fila[0].ValorPagoCentavos.Should().Be(26_899);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed record Cenario(
        Guid Vendedor,
        Guid ContratoId,
        Guid LicencaId,
        FaturaResult Fatura,
        LinhaCobrancaPix Cobranca);

    public sealed record EventoLinha(
        string? Tipo,
        string Resultado,
        string? Motivo);

    public sealed record FilaLinha(
        string Motivo,
        string Estado,
        long? ValorEsperadoCentavos,
        long? ValorPagoCentavos);

    private DbConnectionFactory Factory() => new(_connectionString);

    private ConferenciaProvedorService Conferencia(
        ProvedorFalso provedor)
    {
        var factory = Factory();
        return new ConferenciaProvedorService(
            new ContratoRepository(factory),
            new CredencialProvedorRepository(factory),
            new CobrancaPixRepository(factory),
            new EventoProvedorRepository(factory),
            _protetor, provedor,
            new ConciliacaoPixService(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory),
                new ConciliacaoPixRepository()),
            () => new UnitOfWork(factory),
            NullLogger<ConferenciaProvedorService>.Instance);
    }

    private WebhookProvedorService Webhook(
        ProvedorFalso provedor)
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

    private CobrancaPixService Cobrancas(
        ProvedorFalso provedor)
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
        NpgsqlConnection conn, ProvedorFalso provedor,
        string token = "token-falso")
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

        var cenarioParcial = new Cenario(
            vendedor.Cliente, contratoId, licencaId,
            fatura, null!);
        await SalvarETrocarAmbienteAsync(
            cenarioParcial, provedor, token, "segredo-falso");

        var cobranca = await Cobrancas(provedor).GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        cobranca.Should().NotBeNull();
        return cenarioParcial with { Cobranca = cobranca! };
    }

    private async Task SalvarETrocarAmbienteAsync(
        Cenario cenario, ProvedorFalso provedor,
        string token, string segredo)
    {
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var salva = await new SalvarCredencialProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    _protetor, provedor, uow)
                .HandleAsync(
                    cenario.Vendedor, null,
                    AmbienteProvedor.Teste, token, segredo);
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
                    cenario.Vendedor, null,
                    AmbienteProvedor.Teste);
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
            @"SELECT tipo AS Tipo,
                     resultado AS Resultado,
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
    /// configurado por referência — com falha
    /// configurável por token, para provar que a
    /// falha de um vendedor não bloqueia os outros.
    /// Nenhuma chamada real.
    /// </summary>
    private sealed class ProvedorFalso : IProvedorPix
    {
        private readonly Dictionary<
            string, (EstadoCobrancaProvedor Estado,
                long? ValorPago)> _respostas = new();

        public HashSet<string> TokensQueFalham { get; } =
            new(StringComparer.Ordinal);

        public string Nome => "mercado_pago";

        public void Definir(
            string referencia,
            EstadoCobrancaProvedor estado,
            long? valorPago) =>
            _respostas[referencia] = (estado, valorPago);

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
            if (TokensQueFalham.Contains(
                    credencial.AccessToken))
            {
                return Task.FromResult(
                    ResultadoProvedor
                        .Falha<CobrancaProvedor>(
                            new ErroProvedor(
                                TipoErroProvedor
                                    .ProvedorIndisponivel,
                                "provedor fora do ar " +
                                "(dublê)",
                                503, null)));
            }
            var referencia = idProvedor.StartsWith(
                    "ordem-falsa-", StringComparison.Ordinal)
                ? idProvedor["ordem-falsa-".Length..]
                : idProvedor;
            var (estado, valorPago) = _respostas
                .TryGetValue(referencia, out var resposta)
                ? resposta
                : (EstadoCobrancaProvedor.Pendente,
                    (long?)null);
            return Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor,
                    referencia,
                    estado,
                    27_000,
                    valorPago,
                    null, null,
                    valorPago is null
                        ? null
                        : "transacao-falsa-1",
                    null,
                    estado.ToString(),
                    estado.ToString())));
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
