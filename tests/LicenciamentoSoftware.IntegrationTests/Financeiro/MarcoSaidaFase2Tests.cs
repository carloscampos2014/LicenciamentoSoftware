using System.Data;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// T2.8.1 — Marco de saída da Fase 2 (spec seção 8): licença
/// atrasada percorre os estágios 0 a 5 nos prazos da sua
/// periodicidade (mensal e anual, sugestões da decisão 0.1),
/// compra única quitada nunca entra na régua e qualquer baixa
/// que quita o título que manda reverte o estágio
/// imediatamente, na leitura seguinte. Travessia pelos
/// caminhos de produção — régua do contrato, validação de
/// login com relógio injetado e baixa manual — com PostgreSQL
/// real e datas fixas no passado.
/// </summary>
[Trait("Category", "Integration")]
public class MarcoSaidaFase2Tests : IDisposable
{
    private static readonly Guid TipoPermanente =
        Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTime Inicio = new(2026, 9, 1);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly ClockMutavel _clock = new();
    private bool _disposed;

    public MarcoSaidaFase2Tests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_marco2_{Guid.NewGuid():N}";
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

    // Mensal (carência 5, suspensão/X 15, cancelamento 90):
    // a mesma licença atravessa 0 -> 5 na régua e na validação
    // — 0 a 3 autorizam com aviso, 4 suspende pelo job da
    // tarefa 5.4 (H2), 5 só cancela depois da confirmação do
    // vendedor (H5/E5).
    [Fact]
    public async Task T281_Mensal_PercorreZeroACincoNosPrazos()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(
            conn, vendedor, licenca, "assinatura", "mensal",
            modo: "automatico");

        (int Dias, int Estagio)[] travessia =
        [
            (0, 0), (1, 1), (2, 2), (5, 2), (6, 3), (14, 3),
            (15, 4), (89, 4), (90, 5),
        ];
        foreach (var (dias, estagio) in travessia)
        {
            var regua = await ReguaAsync(
                vendedor.Cliente, contrato.Id, Inicio.AddDays(dias));
            regua.Estagio.Should().Be(estagio,
                $"mensal com {dias} dia(s) de atraso");
            regua.DiasCarencia.Should().Be(5);
            regua.DiasAteSuspensao.Should().Be(15);
            regua.DiasAteCancelamento.Should().Be(90);
        }

        (await ValidarAsync(licenca, Inicio))
            .Financeiro!.Estagio.Should().Be(0);
        (await ValidarAsync(licenca, Inicio.AddDays(1)))
            .Financeiro!.Estagio.Should().Be(1);
        (await ValidarAsync(licenca, Inicio.AddDays(3)))
            .Financeiro!.Estagio.Should().Be(2);
        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(10));
        var restrita = await ValidarAsync(licenca, Inicio.AddDays(10));
        restrita.Financeiro!.Estagio.Should().Be(3);
        restrita.Financeiro.PrazoXDias.Should().Be(15);

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        _clock.Agora = Inicio.AddDays(15).AddHours(15);
        var suspensa = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");

        _clock.Agora = Inicio.AddDays(90).AddHours(15);
        var aguardando = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        aguardando.Financeiro!.EstagioCalculado.Should().Be(5);
        aguardando.Financeiro.AguardandoConfirmacao.Should().BeTrue();

        (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5,
                "90 dias sem pagamento", Inicio.AddDays(90)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>();
        var cancelada = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaCancelada>()
            .Subject;
        cancelada.Financeiro!.Estagio.Should().Be(5);
    }

    // Anual (carência 15, suspensão/X 60, cancelamento 90):
    // mesma travessia, prazos da periodicidade anual.
    [Fact]
    public async Task T281_Anual_PercorreZeroACincoNosPrazos()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(
            conn, vendedor, licenca, "assinatura", "anual",
            modo: "automatico");

        (int Dias, int Estagio)[] travessia =
        [
            (0, 0), (1, 1), (2, 2), (15, 2), (16, 3), (59, 3),
            (60, 4), (89, 4), (90, 5),
        ];
        foreach (var (dias, estagio) in travessia)
        {
            var regua = await ReguaAsync(
                vendedor.Cliente, contrato.Id, Inicio.AddDays(dias));
            regua.Estagio.Should().Be(estagio,
                $"anual com {dias} dia(s) de atraso");
            regua.DiasCarencia.Should().Be(15);
            regua.DiasAteSuspensao.Should().Be(60);
            regua.PrazoXDias.Should().Be(60);
            regua.DiasAteCancelamento.Should().Be(90);
        }

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(30));
        var restrita = await ValidarAsync(licenca, Inicio.AddDays(30));
        restrita.Financeiro!.Estagio.Should().Be(3);
        restrita.Financeiro.PrazoXDias.Should().Be(60);

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(60));
        _clock.Agora = Inicio.AddDays(60).AddHours(15);
        var suspensa = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
    }

    // Compra única quitada nunca entra na régua: contrato
    // encerrado, estágio 0 em qualquer data, fora da lista de
    // inadimplência e validação autorizando sem pendência.
    [Fact]
    public async Task T281_CompraUnicaQuitada_NuncaEntraNaRegua()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(
            conn, vendedor, licenca, "compra_unica", null,
            modo: "automatico", numeroParcelas: 2);

        var parcelas = await TitulosAsync(vendedor.Cliente, contrato.Id);
        parcelas.Should().HaveCount(2);
        foreach (var parcela in parcelas)
        {
            (await BaixarAsync(
                    vendedor.Cliente, parcela.Id,
                    parcela.ValorCentavos, Inicio))
                .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        }

        foreach (var dias in new[] { 0, 30, 90, 365 })
        {
            var regua = await ReguaAsync(
                vendedor.Cliente, contrato.Id, Inicio.AddDays(dias));
            regua.StatusContrato.Should().Be("encerrado");
            regua.Estagio.Should().Be(0);
            regua.EstagioAplicado.Should().Be(0);
        }

        var lista = await InadimplenciaAsync(
            vendedor.Cliente, Inicio.AddDays(365));
        lista.Should().BeEmpty();

        var sucesso = await ValidarAsync(licenca, Inicio.AddDays(365));
        sucesso.Financeiro!.Estagio.Should().Be(0);
        sucesso.Financeiro.Mensagem.Should().BeNull();
    }

    // Qualquer baixa que quita o título que manda reverte na
    // leitura seguinte — do suspenso e até do cancelado
    // calculado ainda sem confirmação.
    [Fact]
    public async Task T281_Baixa_ReverteEstagioImediatamente()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);

        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(
            conn, vendedor, licenca, "assinatura", "mensal",
            modo: "automatico");
        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        _clock.Agora = Inicio.AddDays(15).AddHours(15);
        (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>();

        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        // R$ 270,00 + multa R$ 5,40 + juros de 15 dias R$ 1,35.
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 27_675,
                Inicio.AddDays(15)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var liberada = await ValidarAsync(licenca, Inicio.AddDays(15));
        liberada.Financeiro!.Estagio.Should().Be(0);
        liberada.Financeiro.DiasAtraso.Should().Be(0);
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id, Inicio.AddDays(15)))
            .EstagioAplicado.Should().Be(0);

        // Calculado 5 sem confirmação: baixar o total devido
        // (R$ 270,00 + R$ 5,40 + juros de 90 dias R$ 8,10)
        // também reverte na hora, sem job nenhum.
        var licenca2 = SemearLicenca(conn, vendedor);
        var contrato2 = await CriarContratoAsync(
            conn, vendedor, licenca2, "assinatura", "mensal",
            modo: "automatico");
        (await ReguaAsync(
                vendedor.Cliente, contrato2.Id, Inicio.AddDays(90)))
            .Estagio.Should().Be(5);
        var titulo2 = (await TitulosAsync(vendedor.Cliente, contrato2.Id))
            .Should().ContainSingle().Subject;
        (await BaixarAsync(
                vendedor.Cliente, titulo2.Id, 28_350,
                Inicio.AddDays(90)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        var regua2 = await ReguaAsync(
            vendedor.Cliente, contrato2.Id, Inicio.AddDays(90));
        regua2.Estagio.Should().Be(0);
        regua2.EstagioAplicado.Should().Be(0);
        regua2.AguardandoConfirmacao.Should().BeFalse();
    }

    // Job da tarefa 5.4 (H2): aviso de tolerância já
    // tentado (tarefa 3.3) + aplicação automática dos
    // estágios 3/4 na data de referência, sem confirmação.
    private async Task AplicarEstagiosAsync(
        NpgsqlConnection conn, Guid vendedor, Guid contratoId,
        DateTime referencia)
    {
        var tituloId = conn.QuerySingle<Guid>(
            @"SELECT id FROM titulo
              WHERE contrato_id = @Contrato AND status = 'aberto'
              ORDER BY vencimento, numero LIMIT 1",
            new { Contrato = contratoId });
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
                   3, @DataMarco)
              ON CONFLICT (titulo_id, marco, canal) DO NOTHING",
            new
            {
                Cliente = vendedor,
                Contrato = contratoId,
                Titulo = tituloId,
                Vencimento = Inicio,
                DataMarco = Inicio.AddDays(3),
            });
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AplicacaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<AplicacaoEstagiosAutomaticosService>.Instance);
        var rodada = await servico.ExecutarAsync(referencia);
        rodada.Falhas.Should().Be(0);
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

    private async Task<IReadOnlyList<InadimplenciaItemResult>>
        InadimplenciaAsync(Guid vendedor, DateTime referencia)
    {
        var handler = new ListarInadimplenciaHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, referencia);
        return resultado.Should()
            .BeOfType<ListarInadimplenciaResult.Sucesso>().Subject.Itens;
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

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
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

    private async Task<ValidarLoginResult.Sucesso> ValidarAsync(
        Guid licenca, DateTime referencia)
    {
        _clock.Agora = referencia.AddHours(15);
        var resultado = await HandlerLogin().HandleAsync(
            new ValidarLoginCommand(licenca, "usuario@empresa.com"));
        return resultado.Should()
            .BeOfType<ValidarLoginResult.Sucesso>().Subject;
    }

    private ValidarLoginHandler HandlerLogin() => new(
        new ValidacaoLicencaRepository(
            new DbConnectionFactory(_connectionString)),
        new SessaoRepoNaoUsado(),
        new LogRepoNaoUsado(),
        new UnitOfWorkNaoUsado(),
        _clock,
        NullLogger<ValidarLoginHandler>.Instance);

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid licenca, string tipo, string? periodicidade,
        string? modo, int? numeroParcelas = null)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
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
                Tipo: tipo,
                Periodicidade: periodicidade,
                DataInicio: Inicio,
                DiaVencimento: 1,
                PeriodoTesteDias: 7,
                TipoContagem: "usuario",
                QuantidadeContratada: 3,
                PrecoUnitarioCentavos: 10_000,
                DescontoPercentual: 10m,
                NumeroParcelas: numeroParcelas,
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

    private static VendedorSemeado SemearVendedor(NpgsqlConnection conn)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, TRUE)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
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
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPermanente });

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

    // Relógio injetável: a data de referência da régua é o
    // "hoje" em America/Sao_Paulo derivado daqui (decisão E7);
    // 15h UTC cai no mesmo dia civil em São Paulo.
    private sealed class ClockMutavel : IClock
    {
        public DateTime Agora { get; set; } =
            new(2026, 9, 1, 15, 0, 0, DateTimeKind.Utc);

        public DateTime UtcNow => Agora;
    }

    // Stubs: licença Permanente não usa sessão/UoW no login; o
    // log de validação é fire-and-forget e não é o objeto
    // deste marco.
    private sealed class LogRepoNaoUsado : IValidacaoLogRepository
    {
        public Task InserirAsync(Guid idLicenca, string tipoOperacao,
            string resultado, string? motivoErro = null,
            string? ipOrigem = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class SessaoRepoNaoUsado : ILicencaSessaoRepository
    {
        public Task<SessaoResult?> BuscarPorIdAsync(
            Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessaoResult>> ListarPorLicencaAsync(
            Guid idLicenca, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task EncerrarAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ContarUsuariosDistintosAtivosPorLicencaAsync(
            Guid idLicenca, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ContarAtivasPorUsuarioAsync(
            Guid idLicenca, string identificadorUsuario,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task InserirAsync(
            Domain.Entities.LicencaSessao sessao,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task AtualizarAtividadeAsync(
            Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> EncerrarSessoesInativasAsync(
            DateTime limiteAtividade, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnitOfWorkNaoUsado : IUnitOfWork
    {
        public IDbConnection Connection =>
            throw new NotSupportedException();
        public IDbTransaction Transaction =>
            throw new NotSupportedException();
        public Task BeginAsync(
            IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task RollbackAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
