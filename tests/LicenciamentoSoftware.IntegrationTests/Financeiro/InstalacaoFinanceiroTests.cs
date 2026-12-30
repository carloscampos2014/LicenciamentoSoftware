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
/// Efeito por instalação (spec Fase 2, tarefa 2.4, testes
/// T2.4.1 e T2.4.2): do estágio 2 (tolerância) em diante,
/// instalação nova é recusada com motivo financeiro e
/// ampliação de quantidade também; quem já está registrado
/// segue validando nos estágios 2 e 3 e recebe suspensa no
/// 4; baixa que quita o título que manda destrava na leitura
/// seguinte (E1). Troca de máquina (decisão 0.3/B1,
/// confirmada por Carlos em 13/12/2026) não conta como
/// instalação nova: liberar a antiga gera um crédito que o
/// registro seguinte consome uma vez só. Contrato mensal por
/// instalação de R$ 270,00, quantidade 3, início e vencimento
/// em 01/09/2026, período de teste de 30 dias para a vigência
/// não expirar no meio da travessia, prazos da sugestão 0.1
/// (carência 5, suspensão/X 15, cancelamento 90); relógio
/// injetado em datas fixas no passado.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class InstalacaoFinanceiroTests : IDisposable
{
    private static readonly Guid TipoInstalacao =
        Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTime Inicio = new(2026, 9, 1);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly ClockMutavel _clock = new();
    private bool _disposed;

    public InstalacaoFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_instalacao_{Guid.NewGuid():N}";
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

    // T2.4.1 — instalação nova recusada do estágio 2;
    // registrada valida nos estágios 2 e 3; troca de máquina
    // permitida uma vez por liberação, sem virar porta para
    // instalação adicional.
    [Fact]
    public async Task T241_NovaRecusadaDoEstagio2_TrocaPermitida()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(conn, vendedor, licenca);

        var maquinaA = await RegistrarAsync(licenca, "MAQ-A", Inicio);
        maquinaA.Financeiro!.Estagio.Should().Be(0);

        // Tolerância (3 dias de atraso): máquina adicional é
        // recusada mesmo com vaga livre (1 de 3); a registrada
        // segue validando com aviso.
        var recusada = (await ValidarAsync(
                licenca, "MAQ-B", Inicio.AddDays(3)))
            .Should().BeOfType<
                ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro>()
            .Subject;
        recusada.Financeiro.Estagio.Should().Be(2);
        recusada.Financeiro.StatusFinanceiro.Should().Be("tolerancia");
        (await RegistrarAsync(licenca, "MAQ-A", Inicio.AddDays(3)))
            .Financeiro!.Estagio.Should().Be(2);

        // Restrito (10 dias, aplicado pelo job da 5.4): idem.
        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(10));
        (await ValidarAsync(licenca, "MAQ-B", Inicio.AddDays(10)))
            .Should().BeOfType<
                ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro>()
            .Which.Financeiro.Estagio.Should().Be(3);
        (await RegistrarAsync(licenca, "MAQ-A", Inicio.AddDays(10)))
            .Financeiro!.Estagio.Should().Be(3);

        // Troca de máquina: libera a antiga, registra a nova —
        // mesmo posto, permitido devendo.
        (await LiberarAsync(maquinaA.IdInstalacao))
            .Should().BeOfType<LiberarInstalacaoResult.Sucesso>();
        var maquinaB = await RegistrarAsync(
            licenca, "MAQ-B", Inicio.AddDays(10));
        maquinaB.JaRegistrada.Should().BeFalse();
        maquinaB.Financeiro!.Estagio.Should().Be(3);

        // O crédito foi consumido: a próxima máquina adicional
        // volta a ser recusada, mesmo com vaga livre (1 de 3).
        (await ValidarAsync(licenca, "MAQ-C", Inicio.AddDays(10)))
            .Should().BeOfType<
                ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro>();
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM licenca_instalacao_registrada
              WHERE licenca_id = @Licenca AND ativo = TRUE",
            new { Licenca = licenca }).Should().Be(1);
    }

    // T2.4.2 — registrada recebe suspensa no estágio 4;
    // baixa que quita o título que manda (principal +
    // encargos) reverte na leitura seguinte e a instalação
    // nova volta a registrar.
    [Fact]
    public async Task T242_SuspensaNo4_BaixaDestrava()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(conn, vendedor, licenca);
        await RegistrarAsync(licenca, "MAQ-A", Inicio);

        await AplicarEstagiosAsync(
            conn, vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        var suspensa = (await ValidarAsync(
                licenca, "MAQ-A", Inicio.AddDays(15)))
            .Should().BeOfType<ValidarInstalacaoResult.LicencaSuspensa>()
            .Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");

        // Quitação aos 15 dias: R$ 270,00 + multa de 2%
        // (R$ 5,40) + juros de 1% a.m. por 15 dias (R$ 1,35).
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 27_675, Inicio.AddDays(15)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var destravada = await RegistrarAsync(
            licenca, "MAQ-B", Inicio.AddDays(15));
        destravada.JaRegistrada.Should().BeFalse();
        destravada.Financeiro!.Estagio.Should().Be(0);
        (await RegistrarAsync(licenca, "MAQ-A", Inicio.AddDays(15)))
            .Financeiro!.Estagio.Should().Be(0);
    }

    // T2.4 — ampliação de quantidade recusada do estágio 2;
    // redução continua permitida.
    [Fact]
    public async Task T24_AmpliacaoRecusada_ReducaoPermitida()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(conn, vendedor, licenca);

        var ampliacao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 4, Inicio.AddDays(3));
        ampliacao.Should().BeOfType<AlterarQuantidadeResult.Invalido>()
            .Which.Erros.Should().ContainSingle()
            .Which.Should().Contain("estágio 2");

        var reducao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 2, Inicio.AddDays(3));
        reducao.Should().BeOfType<AlterarQuantidadeResult.Sucesso>()
            .Which.Resultado.QuantidadePendente.Should().Be(2);
    }

    // Licença sem contrato: instalação nova registra como
    // antes do módulo, sem vazar estágio — mesmo com outro
    // contrato vencido no mesmo banco (isolamento). Com
    // contrato e flag desligada, a régua vale igual.
    [Fact]
    public async Task T24_SemContratoRegistraComoHoje_FlagDesligadaNaoEscondeRegua()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var comContrato = SemearLicenca(conn, vendedor);
        await CriarContratoAsync(conn, vendedor, comContrato);

        var semContrato = SemearLicenca(conn, vendedor);
        conn.Execute(
            @"INSERT INTO licenca_instalacao (licenca_id, quantidade_maxima)
              VALUES (@Licenca, 3)",
            new { Licenca = semContrato });
        var novaSemContrato = await RegistrarAsync(
            semContrato, "MAQ-X", Inicio.AddDays(10));
        novaSemContrato.Financeiro.Should().BeNull();

        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = FALSE WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var novaFlagDesligada = (await ValidarAsync(
                comContrato, "MAQ-Y", Inicio.AddDays(10)))
            .Should().BeOfType<
                ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro>()
            .Subject;
        novaFlagDesligada.Financeiro.Estagio.Should().Be(2);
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

    private async Task<ValidarInstalacaoResult> ValidarAsync(
        Guid licenca, string maquina, DateTime referencia)
    {
        _clock.Agora = referencia.AddHours(15);
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ValidarInstalacaoHandler(
            new ValidacaoLicencaRepository(factory),
            new LicencaInstalacaoRepository(factory, uow),
            new ValidacaoLogRepository(factory),
            uow,
            _clock,
            NullLogger<ValidarInstalacaoHandler>.Instance);
        return await handler.HandleAsync(
            new ValidarInstalacaoCommand(licenca, maquina));
    }

    private async Task<ValidarInstalacaoResult.Sucesso> RegistrarAsync(
        Guid licenca, string maquina, DateTime referencia)
    {
        var resultado = await ValidarAsync(licenca, maquina, referencia);
        return resultado.Should()
            .BeOfType<ValidarInstalacaoResult.Sucesso>().Subject;
    }

    private async Task<LiberarInstalacaoResult> LiberarAsync(
        Guid idInstalacao)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new LiberarInstalacaoHandler(
            new LicencaInstalacaoRepository(factory, uow), uow);
        return await handler.HandleAsync(idInstalacao);
    }

    private async Task<AlterarQuantidadeResult> AlterarQuantidadeAsync(
        Guid vendedor, Guid contratoId, int quantidadeNova, DateTime data)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new AlterarQuantidadeHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new AlterarQuantidadeCommand(
            vendedor, null, contratoId, quantidadeNova,
            Data: data, Motivo: "teste T2.4", VencimentoTitulo: null));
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

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor, Guid licenca)
    {
        conn.Execute(
            @"INSERT INTO licenca_instalacao (licenca_id, quantidade_maxima)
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
            PeriodoTesteDias: 30,
            TipoContagem: "instalacao",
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
            ModoAplicacaoEstagios: "automatico"));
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
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoInstalacao });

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
}
