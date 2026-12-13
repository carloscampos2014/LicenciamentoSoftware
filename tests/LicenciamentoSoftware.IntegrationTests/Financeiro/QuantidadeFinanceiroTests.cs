using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Ampliação e redução de quantidade de ponta a ponta com
/// PostgreSQL real (tarefa 1.5, decisões 0.3/D6):
///   T1.5.1 ampliação A2 não gera título no ciclo e o próximo
///          nasce com a quantidade nova; com A1, gera pro-rata
///          dos dias restantes (quitar pro-rata não estende
///          vigência). Uso liberado na hora nos dois casos;
///   T1.5.2 redução não recalcula período pago nem título gerado;
///          fica pendente e vale do próximo título, no uso e na
///          cobrança;
///   T1.5.3 troca de máquina com regra B1 transfere a instalação
///          pelo fluxo existente, sem gerar título e sem passar
///          da quantidade contratada;
///   Compra única: delta é compra nova integral; redução é
///          rejeitada (assento comprado é definitivo).
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos demais
///   testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class QuantidadeFinanceiroTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid TipoInstalacao =
        Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public QuantidadeFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_quantidade_{Guid.NewGuid():N}";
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

    // T1.5.1 (A2, sugestão pré-selecionada): ampliar de 5 para 8
    // no meio do ciclo mensal não gera título no ciclo atual; a
    // licença aceita 8 na hora e o próximo título nasce com 8.
    [Fact]
    public async Task T151_AmpliacaoA2_ProximoTituloComQuantidadeNova()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, TipoPeriodo);
        var licenca = SemearLicenca(conn, vendedor);
        var inicio = DateTime.UtcNow.Date.AddDays(-15);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal",
            quantidade: 5, dataInicio: inicio, diaVencimento: inicio.Day));

        // Data da ampliação no dia seguinte ao vencimento
        // (estágio 1): do estágio 2 em diante a tarefa 2.4
        // recusa ampliação devendo — esse cenário é o
        // T24_AmpliacaoRecusada_ReducaoPermitida.
        var ampliacao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 8, inicio.AddDays(1));
        var sucesso = ampliacao.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("imediata_proximo_titulo");
        sucesso.TituloGerado.Should().BeNull();
        sucesso.Contrato.QuantidadeContratada.Should().Be(8);
        sucesso.Contrato.ValorPeriodoCentavos.Should().Be(80_000);

        // Uso na hora: limite técnico da licença já é 8.
        QuantidadeLicenca(conn, licenca, "usuario").Should().Be(8);

        // Nenhum título novo no ciclo; o gerado não foi reescrito.
        var titulos = await TitulosDoContratoAsync(
            vendedor.Cliente, contrato.Id);
        titulos.Should().ContainSingle()
            .Which.QuantidadeFotografada.Should().Be(5);
        titulos[0].ValorCentavos.Should().Be(50_000);

        // Próximo título nasce com a quantidade nova.
        var geracao = await GerarProximoAsync(vendedor.Cliente, contrato.Id);
        geracao.Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        titulos[1].QuantidadeFotografada.Should().Be(8);
        titulos[1].ValorCentavos.Should().Be(80_000);

        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM evento_trilha WHERE tipo_evento = 'ampliacao'")
            .Should().Be(1);
    }

    // T1.5.1 (A1): pro-rata dos dias restantes do período
    // corrente; quitar o pro-rata não estende a vigência.
    [Fact]
    public async Task T151_AmpliacaoA1_GeraProRataDiasRestantes()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, TipoPeriodo);
        var licenca = SemearLicenca(conn, vendedor);
        var hoje = DateTime.UtcNow.Date;
        var inicio = hoje.AddDays(-15);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal",
            quantidade: 5, dataInicio: inicio, diaVencimento: inicio.Day,
            regraAmpliacao: "pro_rata"));

        // Data da ampliação no dia seguinte ao vencimento
        // (estágio 1): do estágio 2 em diante a tarefa 2.4
        // recusa ampliação devendo — esse cenário é o
        // T24_AmpliacaoRecusada_ReducaoPermitida. O pro-rata
        // conta os dias restantes a partir dessa data.
        var dataAmpliacao = inicio.AddDays(1);
        var ampliacao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 8, dataAmpliacao);
        var sucesso = ampliacao.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("imediata_pro_rata");
        sucesso.TituloGerado.Should().NotBeNull();

        var periodoFim = inicio.AddMonths(1).AddDays(-1);
        var diasPeriodo = (periodoFim - inicio).Days + 1;
        var diasRestantes = (periodoFim - dataAmpliacao).Days + 1;
        var esperado = (long)Math.Round(
            3m * 10_000 * diasRestantes / diasPeriodo,
            0, MidpointRounding.AwayFromZero);
        var proRata = sucesso.TituloGerado!;
        proRata.Tipo.Should().Be("pro_rata");
        proRata.ValorCentavos.Should().Be(esperado);
        proRata.QuantidadeFotografada.Should().Be(3);
        proRata.PeriodoInicio.Should().Be(inicio);
        proRata.PeriodoFim.Should().Be(periodoFim);
        QuantidadeLicenca(conn, licenca, "usuario").Should().Be(8);

        // Quitar o pro-rata não estende vigência: segue só o
        // teste declarado (início + 7 dias).
        var baixa = await BaixarAsync(
            vendedor.Cliente, proRata.Id, proRata.ValorCentavos,
            dataAmpliacao);
        var baixaOk = baixa.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject.Resultado;
        baixaOk.VigenciaFim.Should().Be(inicio.AddDays(7));
    }

    // T1.5.2: redução fica pendente — título gerado e licença
    // seguem com a quantidade antiga; o próximo título aplica.
    [Fact]
    public async Task T152_Reducao_ValeDoProximoTitulo()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, TipoPeriodo);
        var licenca = SemearLicenca(conn, vendedor);
        conn.Execute(
            @"INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
              VALUES (@Licenca, 5)",
            new { Licenca = licenca });
        var inicio = DateTime.UtcNow.Date.AddDays(-15);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal",
            quantidade: 5, dataInicio: inicio, diaVencimento: inicio.Day));

        var reducao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 3);
        var sucesso = reducao.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("pendente_proximo_periodo");
        sucesso.Contrato.QuantidadeContratada.Should().Be(5);
        sucesso.Contrato.QuantidadePendente.Should().Be(3);
        sucesso.Contrato.ValorPeriodoCentavos.Should().Be(50_000);

        // Uso e título gerado intactos até o próximo período.
        QuantidadeLicenca(conn, licenca, "usuario").Should().Be(5);
        var titulos = await TitulosDoContratoAsync(
            vendedor.Cliente, contrato.Id);
        titulos.Should().ContainSingle()
            .Which.ValorCentavos.Should().Be(50_000);

        // Próximo título aplica a redução no uso e na cobrança.
        var geracao = await GerarProximoAsync(vendedor.Cliente, contrato.Id);
        geracao.Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        titulos[1].QuantidadeFotografada.Should().Be(3);
        titulos[1].ValorCentavos.Should().Be(30_000);
        QuantidadeLicenca(conn, licenca, "usuario").Should().Be(3);

        var detalhe = await BuscarContratoAsync(vendedor.Cliente, contrato.Id);
        detalhe.QuantidadeContratada.Should().Be(3);
        detalhe.QuantidadePendente.Should().BeNull();
        detalhe.ValorPeriodoCentavos.Should().Be(30_000);

        // Trilha: registro da redução + aplicação no título.
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM evento_trilha WHERE tipo_evento = 'reducao'")
            .Should().Be(2);
    }

    // T1.5.3: troca de máquina com B1 — libera a antiga e
    // registra a nova pelo fluxo de instalações existente, sem
    // gerar título e sem passar da quantidade contratada.
    [Fact]
    public async Task T153_TrocaDeMaquinaB1_SemTituloSemPassarDoLimite()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, TipoInstalacao);
        var licenca = SemearLicenca(conn, vendedor);
        conn.Execute(
            @"INSERT INTO licenca_instalacao (licenca_id, quantidade_maxima)
              VALUES (@Licenca, 2)",
            new { Licenca = licenca });
        var hoje = DateTime.UtcNow.Date;
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal",
            quantidade: 2, dataInicio: hoje, diaVencimento: hoje.Day,
            tipoContagem: "instalacao"));

        var maquinaA = (await ValidarInstalacaoAsync(licenca, "MAQ-A"))
            .Should().BeOfType<ValidarInstalacaoResult.Sucesso>().Subject;
        (await ValidarInstalacaoAsync(licenca, "MAQ-B"))
            .Should().BeOfType<ValidarInstalacaoResult.Sucesso>();
        // Limite contratado cheio: terceira máquina é recusada.
        (await ValidarInstalacaoAsync(licenca, "MAQ-C"))
            .Should().BeOfType<ValidarInstalacaoResult.LimiteInstalacoesAtingido>()
            .Which.QuantidadeMaxima.Should().Be(2);

        // Troca: libera a antiga, registra a nova — transferência.
        (await LiberarInstalacaoAsync(maquinaA.IdInstalacao))
            .Should().BeOfType<LiberarInstalacaoResult.Sucesso>();
        (await ValidarInstalacaoAsync(licenca, "MAQ-C"))
            .Should().BeOfType<ValidarInstalacaoResult.Sucesso>();

        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM licenca_instalacao_registrada
              WHERE licenca_id = @Licenca AND ativo = TRUE",
            new { Licenca = licenca }).Should().Be(2);
        // Nenhum título nasceu da troca: só o primeiro do contrato.
        (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle();
    }

    // Compra única: delta é compra nova integral e entra na
    // quitação; redução é rejeitada.
    [Fact]
    public async Task CompraUnica_AmpliacaoParcelaDoDelta_ReducaoRejeitada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, TipoPeriodo);
        var licenca = SemearLicenca(conn, vendedor);
        var hoje = DateTime.UtcNow.Date;
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "compra_unica", null,
            quantidade: 2, dataInicio: hoje, diaVencimento: hoje.Day,
            numeroParcelas: 3));

        var reducao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 1);
        reducao.Should().BeOfType<AlterarQuantidadeResult.Invalido>();

        var ampliacao = await AlterarQuantidadeAsync(
            vendedor.Cliente, contrato.Id, 5);
        var sucesso = ampliacao.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("imediata_compra_unica");
        sucesso.TituloGerado.Should().NotBeNull();
        sucesso.TituloGerado!.Numero.Should().Be(4);
        sucesso.TituloGerado.ValorCentavos.Should().Be(30_000);
        QuantidadeLicenca(conn, licenca, "usuario").Should().Be(5);

        // Definitiva só com a parcela da ampliação quitada também.
        var titulos = await TitulosDoContratoAsync(
            vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(4);
        foreach (var titulo in titulos)
        {
            var r = await BaixarAsync(
                vendedor.Cliente, titulo.Id, titulo.ValorCentavos, hoje);
            r.Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        }
        conn.QuerySingle<string>(
            "SELECT status FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().Be("encerrado");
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

    private async Task<ContratoDetalheResult> BuscarContratoAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new BuscarContratoPorIdHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<BuscarContratoResult.Sucesso>().Subject.Contrato;
    }

    private async Task<AlterarQuantidadeResult> AlterarQuantidadeAsync(
        Guid vendedor, Guid contratoId, int quantidadeNova,
        DateTime? data = null)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new AlterarQuantidadeHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new AlterarQuantidadeCommand(
            vendedor, null, contratoId, quantidadeNova,
            Data: data, Motivo: "teste T1.5", VencimentoTitulo: null));
    }

    private async Task<GerarProximoTituloResult> GerarProximoAsync(
        Guid vendedor, Guid contratoId)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new GerarProximoTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new GerarProximoTituloCommand(
            vendedor, null, contratoId, null));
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

    private async Task<IReadOnlyList<TituloResult>> TitulosDoContratoAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private async Task<ValidarInstalacaoResult> ValidarInstalacaoAsync(
        Guid licencaId, string maquina)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ValidarInstalacaoHandler(
            new ValidacaoLicencaRepository(factory),
            new LicencaInstalacaoRepository(factory, uow),
            new ValidacaoLogRepository(factory),
            uow,
            new RelogioFixo(),
            NullLogger<ValidarInstalacaoHandler>.Instance);
        return await handler.HandleAsync(
            new ValidarInstalacaoCommand(licencaId, maquina));
    }

    private async Task<LiberarInstalacaoResult> LiberarInstalacaoAsync(
        Guid idInstalacao)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new LiberarInstalacaoHandler(
            new LicencaInstalacaoRepository(factory, uow), uow);
        return await handler.HandleAsync(idInstalacao);
    }

    private sealed class RelogioFixo : IClock
    {
        public DateTime UtcNow => DateTime.UtcNow;
    }

    private static CriarContratoCommand Comando(
        Guid vendedor, Guid licenca, string tipo, string? periodicidade,
        int quantidade = 1, long precoUnitarioCentavos = 10_000,
        int? numeroParcelas = null,
        DateTime? dataInicio = null,
        int diaVencimento = 11,
        string regraAmpliacao = "proximo_titulo",
        string tipoContagem = "usuario") => new(
        IdCliente: vendedor,
        IdUsuario: null,
        LicencaId: licenca,
        Tipo: tipo,
        Periodicidade: periodicidade,
        DataInicio: dataInicio ?? DateTime.UtcNow.Date,
        DiaVencimento: diaVencimento,
        PeriodoTesteDias: 7,
        TipoContagem: tipoContagem,
        QuantidadeContratada: quantidade,
        PrecoUnitarioCentavos: precoUnitarioCentavos,
        DescontoPercentual: 0,
        NumeroParcelas: numeroParcelas
            ?? (tipo == "compra_unica" ? 3 : null),
        ReferenciaFiscal: null,
        GerarPrimeiroTituloAutomatico: true,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: regraAmpliacao,
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        Regua: null);

    private static int QuantidadeLicenca(
        NpgsqlConnection conn, Guid licencaId, string tipoContagem)
    {
        var tabela = tipoContagem == "instalacao"
            ? "licenca_instalacao"
            : "licenca_usuarios";
        return conn.QuerySingle<int>(
            $"SELECT quantidade_maxima FROM {tabela} WHERE licenca_id = @Id",
            new { Id = licencaId });
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, Guid tipoLicenca)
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
            new { Id = aplicacao, Cliente = cliente, Tipo = tipoLicenca });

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

    private static string ReplaceDatabase(string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = newDatabase,
        };
        return builder.ConnectionString;
    }
}
