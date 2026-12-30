using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Estágio 5 (cancelado) sempre com confirmação humana
/// (Fase 5, tarefa 5.5, issue #307, teste T5.5.1;
/// decisão H5 fechada por Carlos em 16/12/2026): com os
/// estágios 3 e 4 automáticos para todos (H2, tarefa
/// 5.4), cancelar continua sendo decisão comercial —
/// nenhum job cancela contrato. Aos 90 dias de atraso
/// (padrão da Fase 2, decisão E5 — a borda da régua:
/// com 89 ainda não, aos 90 já) o contrato aparece na
/// lista de sugestões de cancelamento, continua
/// suspenso e só cancela com clique e motivo do
/// vendedor, seguindo as regras da Fase 2 (devolução
/// proporcional registrada e paga fora da plataforma,
/// sem reativação). Quitar ou renegociar tira da
/// lista: sugestão é leitura calculada, não registro.
///
/// Exemplo datado (datas passadas e determinísticas):
/// mensal, início e vencimento do primeiro título em
/// 02/03/2025, 3 x R$ 100,00 com 10% = R$ 270,00.
/// Suspenso a partir de 17/03 (15 dias), sugestão a
/// partir de 31/05/2025 (90 dias), 100 dias em
/// 10/06/2025 e pagamento no dia 101 (11/06/2025):
/// R$ 270,00 + multa de 2% (R$ 5,40) + juros de 101
/// dias a 1% a.m. (R$ 9,09) = R$ 284,49.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class SugestoesCancelamentoTests : IDisposable
{
    private static readonly Guid TipoPermanente =
        Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTime Inicio = new(2025, 3, 2);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public SugestoesCancelamentoTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_sugestoes_cancelamento_{Guid.NewGuid():N}";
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

    // T5.5.1 — contrato a 100 dias de atraso com a
    // automação dos estágios 3/4 ligada: o job mantém
    // no máximo o suspenso, o contrato aparece sugerido
    // (não cancelado) e, pagando no dia 101, nada foi
    // cancelado à toa e ele sai da lista.
    [Fact]
    public async Task T551_CemDias_JobNaoCancela_SugeridoSuspenso_PagarDia101SaiDaLista()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));

        // 100 dias de atraso (10/06/2025): rodar o job
        // da 5.4 aplica só o suspenso — e rodar de novo
        // continua sem cancelar nada.
        (await RodarJobAsync(new DateTime(2025, 6, 10)))
            .Aplicados.Should().Be(1);
        (await RodarJobAsync(new DateTime(2025, 6, 10)))
            .Aplicados.Should().Be(0);
        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 6, 10));
        regua.Estagio.Should().Be(5);
        regua.EstagioAplicado.Should().Be(4);
        regua.StatusFinanceiroAplicado.Should().Be("suspensa");
        regua.StatusContrato.Should().NotBe("cancelado");
        regua.AguardandoConfirmacao.Should().BeTrue();
        Aplicacoes(conn, contrato.Id).Should().ContainSingle()
            .Subject.Estagio.Should().Be(4);
        TrilhaCancelamentos(conn, contrato.Id).Should().BeEmpty();

        // Sugerido, com saldo e dias: R$ 270,00 vencidos
        // + multa de R$ 5,40 + juros de 100 dias
        // (R$ 9,00) = R$ 284,40 devidos.
        var sugestao = (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().ContainSingle().Subject;
        sugestao.ContratoId.Should().Be(contrato.Id);
        sugestao.DiasAtraso.Should().Be(100);
        sugestao.DiasAteCancelamento.Should().Be(90);
        sugestao.VencimentoMaisAntigo.Should().Be(Inicio);
        sugestao.SugeridoDesde.Should().Be(new DateTime(2025, 5, 31));
        sugestao.EstagioCalculado.Should().Be(5);
        sugestao.EstagioAplicado.Should().Be(4);
        sugestao.AguardandoConfirmacao.Should().BeTrue();
        sugestao.SaldoVencidoCentavos.Should().Be(27_000);
        sugestao.MultaCentavos.Should().Be(540);
        sugestao.JurosCentavos.Should().Be(900);
        sugestao.TotalVencidoCentavos.Should().Be(28_440);
        sugestao.SaldoTotalAbertoCentavos.Should().Be(27_000);
        sugestao.TotalDevidoCentavos.Should().Be(28_440);
        sugestao.QuantidadeTitulosAbertos.Should().Be(1);

        // Cliente paga no dia 101 (11/06/2025): nada
        // tinha sido cancelado, a quitação reverte pela
        // leitura e o contrato sai da sugestão.
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 28_449,
                new DateTime(2025, 6, 11)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 11)))
            .Should().BeEmpty();
        var quitada = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 6, 11));
        quitada.Estagio.Should().Be(0);
        quitada.EstagioAplicado.Should().Be(0);
        quitada.StatusContrato.Should().NotBe("cancelado");
        TrilhaCancelamentos(conn, contrato.Id).Should().BeEmpty();
    }

    // Borda do prazo (leitura da régua desde a Fase 2,
    // decisão E5): com 89 dias ainda não sugere; aos
    // 90 dias já sugere. O prazo conta do vencimento
    // mais antigo com saldo e o saldo mostrado é o
    // total em aberto, incluindo título a vencer.
    [Fact]
    public async Task Borda90Dias_89NaoSugere_90SugereComSaldoTotal()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));
        // Título seguinte ainda a vencer (02/07/2025),
        // R$ 100,00: entra no saldo total, não no vencido.
        SemearTitulo(conn, contrato.Id, numero: 2,
            valorCentavos: 10_000,
            vencimento: new DateTime(2025, 7, 2));

        // 30/05/2025, 89 dias: suspenso, sem sugestão.
        (await RodarJobAsync(new DateTime(2025, 5, 30)))
            .Aplicados.Should().Be(1);
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 5, 30)))
            .Should().BeEmpty();
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id,
                new DateTime(2025, 5, 30)))
            .Estagio.Should().Be(4);

        // 31/05/2025, 90 dias: sugere, continua suspenso.
        (await RodarJobAsync(new DateTime(2025, 5, 31)))
            .Aplicados.Should().Be(0);
        var sugestao = (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 5, 31)))
            .Should().ContainSingle().Subject;
        sugestao.DiasAtraso.Should().Be(90);
        sugestao.SugeridoDesde.Should().Be(new DateTime(2025, 5, 31));
        sugestao.EstagioAplicado.Should().Be(4);
        sugestao.SaldoVencidoCentavos.Should().Be(27_000);
        // Juros de 90 dias: R$ 8,10; total vencido
        // R$ 283,50. Saldo total em aberto soma o título
        // a vencer: R$ 370,00 de principal.
        sugestao.JurosCentavos.Should().Be(810);
        sugestao.TotalVencidoCentavos.Should().Be(28_350);
        sugestao.SaldoTotalAbertoCentavos.Should().Be(37_000);
        sugestao.TotalDevidoCentavos.Should().Be(38_350);
        sugestao.QuantidadeTitulosAbertos.Should().Be(2);
    }

    // T5.5.1 (clique e motivo) — cancelar sem motivo é
    // recusado e nada muda; com motivo cancela pelo
    // caminho da Fase 2, com quem/quando e o motivo na
    // trilha, e o contrato sai da lista de sugestões.
    [Fact]
    public async Task T551_CancelarSemMotivoRecusa_ComMotivoCancelaComTrilha()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));
        (await RodarJobAsync(new DateTime(2025, 6, 10)))
            .Aplicados.Should().Be(1);
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().ContainSingle();

        // Sem motivo (e com motivo só de espaços):
        // recusado, continua suspenso e sugerido.
        (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5, null,
                new DateTime(2025, 6, 10)))
            .Should().BeOfType<ConfirmarEstagioResult.Invalido>();
        (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5, "   ",
                new DateTime(2025, 6, 10)))
            .Should().BeOfType<ConfirmarEstagioResult.Invalido>();
        var aindaSuspensa = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 6, 10));
        aindaSuspensa.EstagioAplicado.Should().Be(4);
        aindaSuspensa.StatusContrato.Should().NotBe("cancelado");
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().ContainSingle();
        TrilhaCancelamentos(conn, contrato.Id).Should().BeEmpty();

        // Com motivo: cancela (Fase 2 — devolução
        // proporcional registrada, aqui zero porque nada
        // foi pago; títulos abertos continuam devidos).
        var cancelada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5,
                "100 dias sem pagamento e sem contato",
                new DateTime(2025, 6, 10)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>()
            .Subject.Regua;
        cancelada.StatusContrato.Should().Be("cancelado");
        cancelada.EstagioAplicado.Should().Be(5);
        cancelada.DevolucaoProporcionalCentavos.Should().Be(0);

        // Motivo gravado com quem e quando: confirmação
        // de origem vendedor e evento de trilha do ator
        // vendedor, ambos com o motivo e o carimbo.
        var confirmacoes = Aplicacoes(conn, contrato.Id);
        confirmacoes.Should().HaveCount(2);
        var cancelamento = confirmacoes[1];
        cancelamento.Estagio.Should().Be(5);
        cancelamento.Origem.Should().Be("vendedor");
        cancelamento.Motivo.Should()
            .Be("100 dias sem pagamento e sem contato");
        cancelamento.ConfirmadoEm.Should().NotBe(default);
        var trilha = TrilhaCancelamentos(conn, contrato.Id);
        var evento = trilha.Should().ContainSingle().Subject;
        evento.Ator.Should().Be("vendedor");
        evento.Descricao.Should()
            .Contain("100 dias sem pagamento e sem contato");
        evento.CriadoEm.Should().NotBe(default);

        // Cancelado não volta como sugestão, e o job
        // depois do clique não mexe em nada.
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().BeEmpty();
        (await RodarJobAsync(new DateTime(2025, 6, 11)))
            .Aplicados.Should().Be(0);
        TrilhaCancelamentos(conn, contrato.Id)
            .Should().ContainSingle();
    }

    // Renegociar tira da lista: o acordo novo zera o
    // estágio calculado na hora (decisão E4) e não há
    // mais o que cancelar.
    [Fact]
    public async Task Renegociar_SaiDaListaDeSugestoes()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));
        (await RodarJobAsync(new DateTime(2025, 6, 10)))
            .Aplicados.Should().Be(1);
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().ContainSingle();

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id,
                vencimento: new DateTime(2025, 7, 10),
                referencia: new DateTime(2025, 6, 10)))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.EstagioCalculadoApos.Should().Be(0);

        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().BeEmpty();
        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 6, 10));
        regua.Estagio.Should().Be(0);
        regua.StatusContrato.Should().NotBe("cancelado");
        TrilhaCancelamentos(conn, contrato.Id).Should().BeEmpty();
    }

    // Isolamento: outro vendedor não vê a sugestão nem
    // cancela o contrato alheio (decisão D7); o dono,
    // mesmo com a flag desligada, continua vendo.
    [Fact]
    public async Task IsolamentoEntreVendedores_FlagDesligadaNaoBloqueia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));
        (await RodarJobAsync(new DateTime(2025, 6, 10)))
            .Aplicados.Should().Be(1);

        var outro = SemearVendedor(conn, moduloAtivo: true);
        (await SugestoesAsync(
                outro.Cliente, new DateTime(2025, 6, 10)))
            .Should().BeEmpty();
        (await ConfirmarAsync(
                outro.Cliente, contrato.Id, 5,
                "tentativa alheia", new DateTime(2025, 6, 10)))
            .Should().BeOfType<ConfirmarEstagioResult.NaoEncontrado>();
        (await SugestoesAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().ContainSingle();

        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = FALSE " +
            "WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var handler = new ListarSugestoesCancelamentoHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        // Sem controle de flag: o dono continua vendo a
        // sugestão com modulo_financeiro_ativo=false.
        (await handler.HandleAsync(
                vendedor.Cliente, new DateTime(2025, 6, 10)))
            .Should().BeOfType<
                ListarSugestoesCancelamentoResult.Sucesso>()
            .Which.Itens.Should().ContainSingle()
            .Which.ContratoId.Should().Be(contrato.Id);
    }

    private async Task<AplicacaoEstagiosAutomaticosResultado>
        RodarJobAsync(DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AplicacaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<AplicacaoEstagiosAutomaticosService>.Instance);
        return await servico.ExecutarAsync(referencia);
    }

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>()
            .Subject.Titulos;
    }

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos,
        DateTime dataBaixa)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, dataBaixa, valorCentavos,
            "pix_manual", null));
    }

    private async Task<ConfirmarEstagioResult> ConfirmarAsync(
        Guid vendedor, Guid contratoId, int estagio, string? motivo,
        DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ConfirmarEstagioHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId, estagio, motivo, referencia);
    }

    private sealed record AplicacaoGravada(
        int Estagio, string Origem, Guid? TituloId, string Motivo,
        DateTime ConfirmadoEm);

    private static List<AplicacaoGravada> Aplicacoes(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<AplicacaoGravada>(
            @"SELECT estagio AS Estagio, origem AS Origem,
                     titulo_id AS TituloId, motivo AS Motivo,
                     confirmado_em AS ConfirmadoEm
              FROM confirmacao_estagio
              WHERE contrato_id = @Contrato
              ORDER BY confirmado_em, id",
            new { Contrato = contratoId }).AsList();

    private async Task<IReadOnlyList<SugestaoCancelamentoResult>>
        SugestoesAsync(Guid vendedor, DateTime referencia)
    {
        var handler = new ListarSugestoesCancelamentoHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(
            vendedor, referencia);
        return resultado.Should()
            .BeOfType<ListarSugestoesCancelamentoResult.Sucesso>()
            .Subject.Itens;
    }

    private async Task<RenegociarTituloResult> RenegociarAsync(
        Guid vendedor, Guid tituloId, DateTime vencimento,
        DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RenegociarTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new RenegociarTituloCommand(
                vendedor, null, tituloId, "reagendar",
                vencimento, null, 0, null),
            referencia);
    }

    private sealed record EventoCancelamento(
        string Ator, string Descricao, DateTime CriadoEm);

    private static List<EventoCancelamento> TrilhaCancelamentos(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<EventoCancelamento>(
            @"SELECT ator AS Ator, descricao AS Descricao,
                     criado_em AS CriadoEm
              FROM evento_trilha
              WHERE contrato_id = @Contrato
                AND tipo_evento = 'cancelamento_inadimplencia'
              ORDER BY criado_em, id",
            new { Contrato = contratoId }).AsList();

    // Título real gravado direto, para o título a
    // vencer que compõe o saldo total da sugestão.
    private static void SemearTitulo(
        NpgsqlConnection conn, Guid contratoId, int numero,
        long valorCentavos, DateTime vencimento)
    {
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo,
                   valor_centavos, vencimento, status)
              VALUES
                  (@Id, @ContratoId, @Numero, 'periodo',
                   @ValorCentavos, @Vencimento::date, 'aberto')",
            new
            {
                Id = Guid.NewGuid(),
                ContratoId = contratoId,
                Numero = numero,
                ValorCentavos = valorCentavos,
                Vencimento = vencimento,
            });
    }

    private static void SemearAviso(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid contratoId, Guid tituloId, string marco,
        string resultado, DateTime dataMarco)
    {
        conn.Execute(
            @"INSERT INTO aviso_cobranca
                  (id_cliente, contrato_id, titulo_id, marco,
                   canal, destinatario, resultado, motivo,
                   valor_centavos, vencimento, data_marco,
                   data_referencia, proximo_estagio,
                   proximo_marco_em)
              VALUES
                  (@Cliente, @Contrato, @Titulo, @Marco,
                   'email', 'final@teste.local', @Resultado,
                   @Motivo, 27000, @Vencimento, @DataMarco,
                   @DataMarco, 3, @ProximoMarco)",
            new
            {
                Cliente = vendedor.Cliente,
                Contrato = contratoId,
                Titulo = tituloId,
                Marco = marco,
                Resultado = resultado,
                Motivo = resultado == "enviado"
                    ? null
                    : "motivo registrado do aviso",
                Vencimento = Inicio,
                DataMarco = dataMarco,
                ProximoMarco = new DateTime(2025, 3, 8),
            });
    }

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid licenca, string? modo)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios
                  (licenca_id, quantidade_maxima)
              VALUES (@Licenca, 3)",
            new { Licenca = licenca });

        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new CriarContratoCommand(
                IdCliente: vendedor.Cliente,
                IdUsuario: null,
                LicencaId: licenca,
                Tipo: "assinatura",
                Periodicidade: "mensal",
                DataInicio: Inicio,
                DiaVencimento: 2,
                PeriodoTesteDias: 7,
                TipoContagem: "usuario",
                QuantidadeContratada: 3,
                PrecoUnitarioCentavos: 10_000,
                DescontoPercentual: 10m,
                NumeroParcelas: null,
                ReferenciaFiscal: null,
                GerarPrimeiroTituloAutomatico: true,
                PoliticaPosQuitacao: "fim_vigencia_anterior",
                RegraAmpliacao: "proximo_titulo",
                RegraTransferencia: "transferencia_gratuita",
                PoliticaDevolucao: "proporcional",
                Regua: null,
                ModoAplicacaoEstagios: modo));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente
                  (id, razao_social, tipo_inscricao,
                   numero_inscricao, email,
                   modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
            });
        conn.Execute(
            @"INSERT INTO cliente_final
                  (id, id_cliente, razao_social, tipo_inscricao,
                   numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1,
                      @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO aplicacao
                  (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPermanente });

        return new VendedorSemeado(cliente, clienteFinal, aplicacao);
    }

    private static Guid SemearLicenca(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final
                  (id, id_cliente, razao_social, tipo_inscricao,
                   numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1,
                      @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });

        var licenca = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO licenca
                  (id, id_cliente, id_cliente_final, id_aplicativo)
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

}
