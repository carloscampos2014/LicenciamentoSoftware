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
/// Status financeiro na validação (spec Fase 2, tarefas 2.3
/// e 2.5, decisão E6, testes T2.3.1 a T2.3.3 e T2.5.1/
/// T2.5.2): com contrato, a validação devolve estágio,
/// vencimento, quantidade contratada e prazo X — estágios
/// 0 a 3 autorizam com aviso, 4 e 5 negam com a
/// mensagem-padrão, sem controle de flag (conta com
/// modulo_financeiro_ativo=false idem). Sem contrato,
/// valida exatamente como antes do módulo, sem vazar
/// estágio. Contrato mensal de R$ 270,00,
/// quantidade 3, início e vencimento em 01/09/2026, prazos da
/// sugestão 0.1 (carência 5, suspensão/X 15, cancelamento
/// 90); relógio injetado em datas fixas no passado.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class ValidacaoFinanceiroTests : IDisposable
{
    private static readonly Guid TipoPermanente =
        Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTime Inicio = new(2026, 9, 1);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly ClockMutavel _clock = new();
    private bool _disposed;

    public ValidacaoFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_validacao_{Guid.NewGuid():N}";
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

    // T2.3.1 + T2.3.2 — a mesma licença atravessa os estágios
    // conforme o relógio anda: 0 a 3 autorizam com aviso
    // completo, 4 e 5 negam com a mensagem-padrão.
    [Fact]
    public async Task T231T232_EstagiosNaValidacao_AvisoDepoisNegacao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(conn, vendedor, licenca);

        var aVencer = await ValidarAsync(licenca, Inicio);
        aVencer.Financeiro!.Estagio.Should().Be(0);
        aVencer.Financeiro.StatusFinanceiro.Should().Be("a_vencer");
        aVencer.Financeiro.Vencimento.Should().Be(Inicio);
        aVencer.Financeiro.QuantidadeContratada.Should().Be(3);
        aVencer.Financeiro.PrazoXDias.Should().Be(15);
        aVencer.Financeiro.DiasAtraso.Should().Be(0);
        aVencer.Financeiro.ProximoMarcoEm.Should().Be(Inicio.AddDays(1));

        (await ValidarAsync(licenca, Inicio.AddDays(1)))
            .Financeiro!.Estagio.Should().Be(1);
        (await ValidarAsync(licenca, Inicio.AddDays(3)))
            .Financeiro!.Estagio.Should().Be(2);

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(10));
        var restrita = await ValidarAsync(licenca, Inicio.AddDays(10));
        restrita.Financeiro!.Estagio.Should().Be(3);
        restrita.Financeiro.StatusFinanceiro.Should().Be("restrita");
        restrita.Financeiro.DiasAtraso.Should().Be(10);
        restrita.Financeiro.ProximoMarcoEm.Should()
            .Be(Inicio.AddDays(15));
        restrita.Financeiro.Mensagem.Should().BeNull();

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        _clock.Agora = Inicio.AddDays(15).AddHours(15);
        var suspensa = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");
        suspensa.Financeiro.ProximoMarcoEm.Should()
            .Be(Inicio.AddDays(90));

        // Cancelamento sempre pede confirmação (H5) — sem
        // clique, devolve suspensa aguardando confirmação;
        // confirmado, vira cancelada.
        _clock.Agora = Inicio.AddDays(90).AddHours(15);
        var aguardando = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        aguardando.Financeiro!.Estagio.Should().Be(4);
        aguardando.Financeiro.EstagioCalculado.Should().Be(5);
        aguardando.Financeiro.AguardandoConfirmacao.Should().BeTrue();

        var factory = new DbConnectionFactory(_connectionString);
        using (var uow = new UnitOfWork(factory))
        {
            var confirmar = new ConfirmarEstagioHandler(
                new ContratoRepository(factory), uow);
            (await confirmar.HandleAsync(
                    vendedor.Cliente, null, contrato.Id, 5,
                    "90 dias sem pagamento", Inicio.AddDays(90)))
                .Should().BeOfType<ConfirmarEstagioResult.Sucesso>();
        }

        var cancelada = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaCancelada>()
            .Subject;
        cancelada.Financeiro!.Estagio.Should().Be(5);
        cancelada.Financeiro.Mensagem.Should().Be("Licença cancelada.");
    }

    // T2.3.1 — licença sem contrato financeiro valida como
    // hoje: sucesso sem campo aditivo, mesmo com outro
    // contrato vencido no mesmo banco (isolamento entre
    // licenças/vendedores).
    [Fact]
    public async Task T231_SemContrato_ValidaComoHoje()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var comContrato = SemearLicenca(conn, vendedor);
        await CriarContratoMensalAsync(conn, vendedor, comContrato);
        var semContrato = SemearLicenca(conn, vendedor);

        var sucesso = await ValidarAsync(semContrato, Inicio.AddDays(90));

        sucesso.Financeiro.Should().BeNull();
    }

    // Teste-chave (T2.3.3 invertido): conta com
    // modulo_financeiro_ativo=false cria contrato, o job
    // aplica a suspensão e a validação considera a régua —
    // suspensa no estágio 4, como qualquer conta.
    [Fact]
    public async Task T233_ContaComFlagDesligada_ValidacaoConsideraReguaESuspensao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: false);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(conn, vendedor, licenca);

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        _clock.Agora = Inicio.AddDays(15).AddHours(15);
        var suspensa = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.StatusFinanceiro.Should().Be("suspensa");
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");
    }

    // T2.5.1 — efeito por usuário na fronteira certa: nos
    // estágios 1 a 3 a validação devolve a pendência e o
    // login é permitido; a partir de X dias (15 no mensal)
    // devolve suspensa com a mensagem-padrão, para o software
    // do vendedor bloquear. A véspera de X ainda permite.
    [Fact]
    public async Task T251_AntesDeX_LoginPermitido_APartirDeX_Suspensa()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato =
            await CriarContratoMensalAsync(conn, vendedor, licenca);

        var vencida = await ValidarAsync(licenca, Inicio.AddDays(1));
        vencida.Financeiro!.Estagio.Should().Be(1);
        vencida.Financeiro.StatusFinanceiro.Should().Be("vencida");
        vencida.Financeiro.PrazoXDias.Should().Be(15);
        vencida.Financeiro.QuantidadeContratada.Should().Be(3);
        vencida.Financeiro.Mensagem.Should().BeNull();

        var tolerancia = await ValidarAsync(licenca, Inicio.AddDays(3));
        tolerancia.Financeiro!.Estagio.Should().Be(2);
        tolerancia.Financeiro.StatusFinanceiro.Should().Be("tolerancia");

        // Restrito aplicado pelo job da tarefa 5.4 (H2),
        // depois do aviso de tolerância: sem a aplicação
        // gravada, o aplicado ficaria em tolerância.
        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(10));
        var restrita = await ValidarAsync(licenca, Inicio.AddDays(10));
        restrita.Financeiro!.Estagio.Should().Be(3);
        restrita.Financeiro.StatusFinanceiro.Should().Be("restrita");
        restrita.Financeiro.DiasAtraso.Should().Be(10);
        restrita.Financeiro.ProximoMarcoEm.Should()
            .Be(Inicio.AddDays(15));

        // Véspera de X: 14 dias de atraso, login ainda permitido.
        var vespera = await ValidarAsync(licenca, Inicio.AddDays(14));
        vespera.Financeiro!.Estagio.Should().Be(3);
        vespera.Financeiro.DiasAtraso.Should().Be(14);

        // Em X dias, aplicado pelo job: suspensa, com a
        // mensagem-padrão.
        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        _clock.Agora = Inicio.AddDays(15).AddHours(15);
        var suspensa = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.StatusFinanceiro.Should().Be("suspensa");
        suspensa.Financeiro.DiasAtraso.Should().Be(15);
        suspensa.Financeiro.PrazoXDias.Should().Be(15);
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");
    }

    // T2.5.2 — baixado o título que manda, a validação volta
    // a permitir na leitura seguinte; e nenhum usuário é
    // criado na plataforma: o identificador do login é só uma
    // string para a contagem, sem cadastro nem papel.
    [Fact]
    public async Task T252_BaixadoTitulo_VoltaPermitir_SemCriarUsuario()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato =
            await CriarContratoMensalAsync(conn, vendedor, licenca);
        var usuariosAntes = ContarUsuarios(conn);

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        _clock.Agora = Inicio.AddDays(15).AddHours(15);
        (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>();

        // Quitação aos 15 dias: R$ 270,00 + multa de 2%
        // (R$ 5,40) + juros de 1% a.m. por 15 dias (R$ 1,35).
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 27_675, Inicio.AddDays(15)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var liberada = await ValidarAsync(licenca, Inicio.AddDays(15));
        liberada.Financeiro!.Estagio.Should().Be(0);
        liberada.Financeiro.StatusFinanceiro.Should().Be("a_vencer");
        liberada.Financeiro.DiasAtraso.Should().Be(0);
        liberada.Financeiro.Mensagem.Should().BeNull();

        ContarUsuarios(conn).Should().Be(usuariosAntes);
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

    private static long ContarUsuarios(NpgsqlConnection conn) =>
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM usuario");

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

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor, Guid licenca)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
              VALUES (@Licenca, 3)",
            new { Licenca = licenca });

        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: Inicio,
            DiaVencimento: 1,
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
            // Modo histórico gravado; desde a H2 quem aplica
            // 3/4 é o job da tarefa 5.4, para todos.
            ModoAplicacaoEstagios: "automatico"));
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
    // destes testes.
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
