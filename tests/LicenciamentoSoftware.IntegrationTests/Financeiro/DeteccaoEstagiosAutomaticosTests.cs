using System.Globalization;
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
/// Detecção automática dos estágios 1 e 2 com PostgreSQL
/// real (Fase 3, tarefa 3.2, issue #291; decisões F1/F7).
/// Cobre T3.2.1 da spec: transição para vencido (1) e
/// tolerância (2) registrada na trilha com origem automática
/// e marco de aviso para a 3.3, sem confirmação; estágios
/// 3 e 4 são aplicados pelo job da tarefa 5.4 para todos
/// (H2, sem flag) e o cancelamento confirma (H5).
/// Nenhum e-mail é enviado nesta tarefa — "avisada" aqui é o
/// marco registrado que a 3.3 consome.
///
/// Exemplo datado (datas passadas e determinísticas): mensal,
/// início e vencimento do primeiro título em 02/03/2025
/// (domingo), 3 x R$ 100,00 com 10% = R$ 270,00, carência
/// mensal de 5 dias. Estágio 1 em 03/03, estágio 2 de 04/03
/// a 07/03, restrito (3) a partir de sábado 08/03 — aviso
/// prévio deve ser tentado na sexta 07/03 (F7) —, suspenso
/// (4) em 17/03 e cancelamento (5) em 31/05/2025.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class DeteccaoEstagiosAutomaticosTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Inicio = new(2025, 3, 2);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public DeteccaoEstagiosAutomaticosTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_deteccao_estagios_{Guid.NewGuid():N}";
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
            conn.Execute($"DROP DATABASE IF EXISTS \"{_testDatabase}\" WITH (FORCE)");
        }
        catch
        {
            // Ignora falha no cleanup
        }
    }

    // T3.2.1 (manual histórico) — 0 -> 1 -> 2 registrados
    // sem clique, uma vez cada, com marco e aviso prévio
    // em dia útil; rodar de novo é no-op. Ao chegar no
    // restrito (3), a detecção não registra transição dura
    // — quem aplica é o job da tarefa 5.4, depois do aviso
    // de tolerância, sem confirmação (H2).
    [Fact]
    public async Task T321_Manual_Transicoes1E2RegistradasSemConfirmacao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        contrato.ModoAplicacaoEstagios.Should().Be("manual");
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        titulo.Vencimento.Should().Be(Inicio);
        titulo.ValorCentavos.Should().Be(27_000);

        // No vencimento ainda é estágio 0: nada registrado.
        (await RodarJobAsync(Inicio)).TransicoesRegistradas.Should().Be(0);
        Transicoes(conn, contrato.Id).Should().BeEmpty();

        // 03/03/2025, primeiro dia de atraso: estágio 1.
        var rodada1 = await RodarJobAsync(new DateTime(2025, 3, 3));
        rodada1.TransicoesRegistradas.Should().Be(1);
        rodada1.Falhas.Should().Be(0);

        var transicoes = Transicoes(conn, contrato.Id);
        var vencido = transicoes.Should().ContainSingle().Subject;
        vencido.Estagio.Should().Be(1);
        vencido.TituloId.Should().Be(titulo.Id);
        vencido.Ator.Should().Be("sistema");
        vencido.Origem.Should().Be("automática");
        vencido.MarcoAviso.Should().Be("vencido");
        vencido.DataReferencia.Should().Be("2025-03-03");
        vencido.DataEstagioRestritivo.Should().Be("2025-03-08");
        // Restrito começa no sábado: aviso prévio na sexta (F7).
        vencido.AvisoPrevioRestritivoEm.Should().Be("2025-03-07");
        vencido.Descricao.Should().Contain("sem confirmação");

        // Aplicado acompanha o calculado sem confirmação
        // gravada nenhuma.
        var regua1 = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 3));
        regua1.Estagio.Should().Be(1);
        regua1.EstagioAplicado.Should().Be(1);
        regua1.AguardandoConfirmacao.Should().BeFalse();
        regua1.EstagioConfirmado.Should().BeNull();
        Confirmacoes(conn, contrato.Id).Should().Be(0);

        // Idempotência: mesma data de novo, nada duplica.
        (await RodarJobAsync(new DateTime(2025, 3, 3)))
            .TransicoesRegistradas.Should().Be(0);
        Transicoes(conn, contrato.Id).Should().ContainSingle();

        // 04/03/2025, segundo dia: estágio 2 (tolerância).
        (await RodarJobAsync(new DateTime(2025, 3, 4)))
            .TransicoesRegistradas.Should().Be(1);
        transicoes = Transicoes(conn, contrato.Id);
        transicoes.Should().HaveCount(2);
        var tolerancia = transicoes.Single(t => t.Estagio == 2);
        tolerancia.TituloId.Should().Be(titulo.Id);
        tolerancia.Ator.Should().Be("sistema");
        tolerancia.Origem.Should().Be("automática");
        tolerancia.MarcoAviso.Should().Be("tolerancia");
        tolerancia.DataReferencia.Should().Be("2025-03-04");
        tolerancia.AvisoPrevioRestritivoEm.Should().Be("2025-03-07");

        // Restante da carência (05/03 a 07/03): continua 2,
        // nenhum registro novo.
        (await RodarJobAsync(new DateTime(2025, 3, 5)))
            .TransicoesRegistradas.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 3, 7)))
            .TransicoesRegistradas.Should().Be(0);
        Transicoes(conn, contrato.Id).Should().HaveCount(2);

        var regua2 = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 7));
        regua2.Estagio.Should().Be(2);
        regua2.EstagioAplicado.Should().Be(2);
        regua2.AguardandoConfirmacao.Should().BeFalse();

        // 08/03/2025: restrito calculado (3). A detecção
        // não registra transição dura e, antes do job da
        // 5.4, o aplicado ainda é tolerância — sem aguardar
        // clique nenhum (H2).
        (await RodarJobAsync(new DateTime(2025, 3, 8)))
            .TransicoesRegistradas.Should().Be(0);
        Transicoes(conn, contrato.Id).Should().HaveCount(2);
        var regua3 = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 8));
        regua3.Estagio.Should().Be(3);
        regua3.EstagioAplicado.Should().Be(2);
        regua3.AguardandoConfirmacao.Should().BeFalse();

        // Aviso de tolerância tentado + job da 5.4: o
        // restrito entra sozinho, mesmo no modo histórico
        // "manual"; confirmar à mão é no-op.
        SemearAvisoTolerancia(conn, vendedor, contrato.Id, titulo.Id);
        (await RodarAplicacaoAsync(new DateTime(2025, 3, 8)))
            .Aplicados.Should().Be(1);
        var confirmada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 3,
                "Restringir até regularizar", new DateTime(2025, 3, 8)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>()
            .Subject.Regua;
        confirmada.EstagioAplicado.Should().Be(3);
        Confirmacoes(conn, contrato.Id).Should().Be(1);
    }

    // T3.2.1 (automático histórico) — 3/4 entram pelo job
    // da 5.4 depois do aviso de tolerância, a detecção não
    // registra transição dura, e o cancelamento (5)
    // continua pedindo confirmação sempre (H5).
    [Fact]
    public async Task T321_Automatico_3E4Aplicam_CancelamentoConfirma()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: "automatico");

        // 1 e 2 também no automático, sem confirmação.
        (await RodarJobAsync(new DateTime(2025, 3, 3)))
            .TransicoesRegistradas.Should().Be(1);
        (await RodarJobAsync(new DateTime(2025, 3, 4)))
            .TransicoesRegistradas.Should().Be(1);
        Confirmacoes(conn, contrato.Id).Should().Be(0);

        // Restrito e suspenso: detecção não registra nada
        // novo; quem aplica é o job da 5.4, depois do aviso
        // de tolerância tentado.
        var tituloAuto = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAvisoTolerancia(
            conn, vendedor, contrato.Id, tituloAuto.Id);
        (await RodarJobAsync(new DateTime(2025, 3, 8)))
            .TransicoesRegistradas.Should().Be(0);
        (await RodarAplicacaoAsync(new DateTime(2025, 3, 8)))
            .Aplicados.Should().Be(1);
        var restrita = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 8));
        restrita.EstagioAplicado.Should().Be(3);
        restrita.AguardandoConfirmacao.Should().BeFalse();

        (await RodarJobAsync(new DateTime(2025, 3, 17)))
            .TransicoesRegistradas.Should().Be(0);
        (await RodarAplicacaoAsync(new DateTime(2025, 3, 17)))
            .Aplicados.Should().Be(1);
        var suspensa = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 17));
        suspensa.Estagio.Should().Be(4);
        suspensa.EstagioAplicado.Should().Be(4);
        Transicoes(conn, contrato.Id).Should().HaveCount(2);

        // 31/05/2025, 90 dias: calculado 5, aplicado fica 4
        // aguardando — cancelamento sempre confirma (H5/E5).
        (await RodarJobAsync(new DateTime(2025, 5, 31)))
            .TransicoesRegistradas.Should().Be(0);
        var aguardando = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 5, 31));
        aguardando.Estagio.Should().Be(5);
        aguardando.EstagioAplicado.Should().Be(4);
        aguardando.AguardandoConfirmacao.Should().BeTrue();

        var cancelada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5,
                "90 dias sem pagamento", new DateTime(2025, 5, 31)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>()
            .Subject.Regua;
        cancelada.StatusContrato.Should().Be("cancelado");
        cancelada.EstagioAplicado.Should().Be(5);
    }

    // Pulo 0 -> 2 (job parado ou contrato que nasce
    // vencido): registra só o estágio vigente, sem rajada
    // retroativa do estágio 1. Pulo direto para estágio
    // duro não registra 1/2 retroativamente.
    [Fact]
    public async Task PuloDireto_RegistraSoEstagioVigenteSemRajada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var pulouPara2 = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        var pulouPara3 = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);

        // Primeira rodada já em 05/03/2025 (3 dias de atraso,
        // estágio 2) para os dois contratos.
        var rodada = await RodarJobAsync(new DateTime(2025, 3, 5));
        rodada.TransicoesRegistradas.Should().Be(2);
        var transicoes = Transicoes(conn, pulouPara2.Id);
        transicoes.Should().ContainSingle()
            .Subject.Estagio.Should().Be(2);
        transicoes.Single().MarcoAviso.Should().Be("tolerancia");

        // Contrato novo cuja primeira rodada já é no restrito
        // (10/03/2025): nada de 1/2 retroativo.
        var nasceuDuro = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        (await RodarJobAsync(new DateTime(2025, 3, 10)))
            .TransicoesRegistradas.Should().Be(0);
        Transicoes(conn, nasceuDuro.Id).Should().BeEmpty();
        var regua = await ReguaAsync(
            vendedor.Cliente, nasceuDuro.Id, new DateTime(2025, 3, 10));
        regua.Estagio.Should().Be(3);
        // Sem aviso de tolerância tentado, o job da 5.4
        // ainda não aplicou — e não aguarda clique (H2).
        regua.EstagioAplicado.Should().Be(2);
        regua.AguardandoConfirmacao.Should().BeFalse();
        Transicoes(conn, pulouPara3.Id).Should().ContainSingle();
    }

    // Regularizou e atrasou de novo: a baixa que quita fecha
    // o episódio com retorno registrado, e o título seguinte
    // vencido gera transição nova (não é engolida pela
    // antiga). Baixa de 03/03/2025: R$ 270,00 + multa de 2%
    // (R$ 5,40) + juros de 1 dia a 1% a.m. (R$ 0,09).
    [Fact]
    public async Task RegularizouEAtrasouDeNovo_TransicaoNovaRegistrada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        var titulo1 = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        (await RodarJobAsync(new DateTime(2025, 3, 3)))
            .TransicoesRegistradas.Should().Be(1);

        (await BaixarAsync(
                vendedor.Cliente, titulo1.Id, 27_549,
                new DateTime(2025, 3, 3)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        // Episódio fecha: retorno a a_vencer registrado uma
        // única vez.
        var retorno = await RodarJobAsync(new DateTime(2025, 3, 3));
        retorno.RetornosRegistrados.Should().Be(1);
        retorno.TransicoesRegistradas.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 3, 4)))
            .RetornosRegistrados.Should().Be(0);
        var transicoes = Transicoes(conn, contrato.Id);
        transicoes.Should().HaveCount(2);
        transicoes.Single(t => t.Estagio == 0)
            .TituloId.Should().Be(titulo1.Id);

        // Título seguinte gerado à mão, vencimento 02/04/2025;
        // em 03/04 ele vence e a transição é nova.
        var titulo2 = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2025, 4, 2)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        titulo2.Vencimento.Should().Be(new DateTime(2025, 4, 2));

        (await RodarJobAsync(new DateTime(2025, 4, 2)))
            .TransicoesRegistradas.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 4, 3)))
            .TransicoesRegistradas.Should().Be(1);

        transicoes = Transicoes(conn, contrato.Id);
        transicoes.Should().HaveCount(3);
        transicoes.Where(t => t.Estagio == 1).Should().HaveCount(2);
        transicoes.Single(t =>
                t.Estagio == 1 && t.TituloId == titulo2.Id)
            .DataReferencia.Should().Be("2025-04-03");
    }

    // F1: vale para todo contrato — compra única também
    // detecta, inclusive com a flag desligada, e contrato
    // de outro vendedor não vaza na régua.
    [Fact]
    public async Task CompraUnicaDetecta_FlagDesligadaTambemEntra_Isolamento()
    {
        using var conn = Abrir();
        var ligado = SemearVendedor(conn, moduloAtivo: true);
        var desligado = SemearVendedor(conn, moduloAtivo: true);
        var contratoLigado = await CriarContratoMensalAsync(
            conn, ligado, modo: null);
        var contratoDesligado = await CriarContratoMensalAsync(
            conn, desligado, modo: null);
        var compraUnica = await CriarCompraUnicaAsync(conn, ligado);
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = desligado.Cliente });

        // Sem controle de flag: o job detecta também o
        // vendedor com modulo_financeiro_ativo=false.
        var rodada = await RodarJobAsync(new DateTime(2025, 3, 3));
        rodada.TransicoesRegistradas.Should().Be(3);
        rodada.Falhas.Should().Be(0);
        Transicoes(conn, contratoLigado.Id).Should().ContainSingle()
            .Subject.Estagio.Should().Be(1);
        Transicoes(conn, compraUnica.Id).Should().ContainSingle()
            .Subject.Estagio.Should().Be(1);
        Transicoes(conn, contratoDesligado.Id).Should().ContainSingle()
            .Subject.Estagio.Should().Be(1);

        // Isolamento: outro vendedor, com ou sem flag, não
        // enxerga o contrato alheio (D7).
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        (await handler.HandleAsync(
                desligado.Cliente, contratoLigado.Id,
                new DateTime(2025, 3, 3)))
            .Should().BeOfType<ObterReguaResult.NaoEncontrado>();
        var outro = SemearVendedor(conn, moduloAtivo: true);
        (await handler.HandleAsync(
                outro.Cliente, contratoLigado.Id,
                new DateTime(2025, 3, 3)))
            .Should().BeOfType<ObterReguaResult.NaoEncontrado>();
    }

    // Falha em um contrato não derruba o lote: trigger de
    // teste rejeita a gravação da transição de um contrato,
    // o outro registra, e o resumo conta a falha. Lote de 1
    // também prova a varredura por cursor.
    [Fact]
    public async Task FalhaEmUmContrato_NaoDerrubaOLote()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var quebrado = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        var bom = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        var quebradoId = quebrado.Id.ToString(
            "D", CultureInfo.InvariantCulture);
        conn.Execute(
            $@"CREATE FUNCTION falhar_transicao_teste() RETURNS trigger AS $$
               BEGIN
                   IF NEW.tipo_evento = 'transicao_estagio'
                      AND NEW.contrato_id = '{quebradoId}' THEN
                       RAISE EXCEPTION 'falha simulada no teste';
                   END IF;
                   RETURN NEW;
               END;
               $$ LANGUAGE plpgsql");
        conn.Execute(
            @"CREATE TRIGGER trg_falhar_transicao_teste
              BEFORE INSERT ON evento_trilha
              FOR EACH ROW EXECUTE FUNCTION falhar_transicao_teste()");

        var rodada = await RodarJobAsync(
            new DateTime(2025, 3, 3), tamanhoLote: 1);
        rodada.ContratosVarridos.Should().Be(2);
        rodada.TransicoesRegistradas.Should().Be(1);
        rodada.Falhas.Should().Be(1);
        Transicoes(conn, bom.Id).Should().ContainSingle();
        Transicoes(conn, quebrado.Id).Should().BeEmpty();
    }

    // V021: o tipo 'transicao_estagio' é aceito na trilha, o
    // índice parcial existe e tipo fora da lista continua
    // recusado pelo CHECK (tipos da V015 preservados).
    [Fact]
    public async Task V021_TipoTransicaoAceito_IndiceExiste_CheckPreservado()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);

        (await RodarJobAsync(new DateTime(2025, 3, 3)))
            .TransicoesRegistradas.Should().Be(1);

        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM pg_indexes
              WHERE indexname = 'idx_evento_trilha_transicao_estagio'")
            .Should().Be(1);

        var invalido = () => conn.Execute(
            @"INSERT INTO evento_trilha
                  (contrato_id, tipo_evento, descricao, ator)
              VALUES (@Id, 'tipo_inventado', 'x', 'sistema')",
            new { Id = contrato.Id });
        invalido.Should().Throw<PostgresException>();
    }

    private async Task<DeteccaoEstagiosAutomaticosResultado> RodarJobAsync(
        DateTime dataReferencia, int tamanhoLote = 100)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new DeteccaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<DeteccaoEstagiosAutomaticosService>.Instance,
            tamanhoLote);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<AplicacaoEstagiosAutomaticosResultado>
        RodarAplicacaoAsync(DateTime dataReferencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AplicacaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<AplicacaoEstagiosAutomaticosService>.Instance);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private static void SemearAvisoTolerancia(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid contratoId, Guid tituloId)
    {
        conn.Execute(
            @"INSERT INTO aviso_cobranca
                  (id_cliente, contrato_id, titulo_id, marco,
                   canal, destinatario, resultado,
                   valor_centavos, vencimento, data_marco,
                   data_referencia, proximo_estagio,
                   proximo_marco_em)
              VALUES
                  (@Cliente, @Contrato, @Titulo, 'tolerancia',
                   'email', 'final@teste.local', 'enviado',
                   27000, @Vencimento, @DataMarco, @DataMarco,
                   3, @DataMarco)",
            new
            {
                Cliente = vendedor.Cliente,
                Contrato = contratoId,
                Titulo = tituloId,
                Vencimento = Inicio,
                DataMarco = new DateTime(2025, 3, 7),
            });
    }

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<ConfirmarEstagioResult> ConfirmarAsync(
        Guid vendedor, Guid contratoId, int estagio, string motivo,
        DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ConfirmarEstagioHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId, estagio, motivo, referencia);
    }

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos, DateTime dataBaixa)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, dataBaixa, valorCentavos,
            "pix_manual", null));
    }

    private async Task<GerarProximoTituloResult> GerarProximoAsync(
        Guid vendedor, Guid contratoId, DateTime? vencimento = null)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new GerarProximoTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new GerarProximoTituloCommand(
            vendedor, null, contratoId, vencimento));
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor, string? modo)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        return await CriarContratoAsync(new CriarContratoCommand(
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
    }

    private async Task<ContratoDetalheResult> CriarCompraUnicaAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 1);
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "compra_unica",
            Periodicidade: null,
            DataInicio: Inicio,
            DiaVencimento: 2,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 1,
            PrecoUnitarioCentavos: 162_000,
            DescontoPercentual: 0,
            NumeroParcelas: 6,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null));
    }

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        CriarContratoCommand comando)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(comando);
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;
    }

    // Público porque o Dapper materializa por reflexão.
    public sealed record LinhaTransicao(
        int Estagio,
        Guid? TituloId,
        string Ator,
        string? Origem,
        string? MarcoAviso,
        string? DataReferencia,
        string? DataEstagioRestritivo,
        string? AvisoPrevioRestritivoEm,
        string? Descricao);

    private static List<LinhaTransicao> Transicoes(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<LinhaTransicao>(
            @"SELECT (dados_depois->>'Estagio')::int AS ""Estagio"",
                     titulo_id AS ""TituloId"",
                     ator AS ""Ator"",
                     dados_depois->>'Origem' AS ""Origem"",
                     dados_depois->>'MarcoAviso' AS ""MarcoAviso"",
                     dados_depois->>'DataReferencia' AS ""DataReferencia"",
                     dados_depois->>'DataEstagioRestritivo'
                         AS ""DataEstagioRestritivo"",
                     dados_depois->>'AvisoPrevioRestritivoEm'
                         AS ""AvisoPrevioRestritivoEm"",
                     descricao AS ""Descricao""
              FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'transicao_estagio'
              ORDER BY criado_em, id",
            new { Id = contratoId }).AsList();

    private static int Confirmacoes(NpgsqlConnection conn, Guid contratoId) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM confirmacao_estagio
              WHERE contrato_id = @Id",
            new { Id = contratoId });

    private static void SemearQuantidadeLicenca(
        NpgsqlConnection conn, Guid licencaId, int quantidade)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
              VALUES (@Licenca, @Quantidade)",
            new { Licenca = licencaId, Quantidade = quantidade });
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
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
            });
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1, @Doc, @Email)",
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
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente, Doc = sufixo,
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
}
