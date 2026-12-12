using System.Globalization;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// T1.7.1 — Matriz do marco de saída da Fase 1 (spec seção 7):
/// um contrato de cada periodicidade (mensal, trimestral,
/// quadrimestral, semestral, anual e compra única) e de cada
/// tipo de contagem (usuário e instalação) gera o título certo,
/// a baixa quita e a vigência estende em exatamente um período
/// (compra única: provisória até a última parcela, definitiva
/// depois). Ciclo completo pelos caminhos de produção —
/// cadastro do contrato (D1/D2), título fotografado (D4), baixa
/// manual (D5) e trilha — com PostgreSQL real.
///
/// Conta de cada célula: quantidade 3 x unitário R$ 100,00 com
/// 10% de desconto = R$ 270,00 por mês de período (D4, um
/// arredondamento). Início 11/11/2026 + 7 dias de teste
/// declarado = vigência inicial até 18/11/2026; quitando, soma
/// os meses da periodicidade sobre 18/11 (política sugerida
/// 0.2-A: fim da vigência anterior). Compra única em 2 parcelas
/// de R$ 135,00.
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos demais
///   testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class MarcoSaidaFase1Tests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid TipoInstalacao =
        Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTime Inicio = new(2026, 11, 11);
    private static readonly DateTime FimDoTeste = new(2026, 11, 18);
    private static readonly string[] EventosCiclo =
    {
        "criacao", "vinculo_licenca", "titulo_gerado",
        "vigencia", "baixa", "quitacao",
    };

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public MarcoSaidaFase1Tests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_marco_{Guid.NewGuid():N}";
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

    // 6 periodicidades x 2 contagens = 12 células do marco.
    // valorTitulo: título do período (assinatura) ou cada
    // parcela (compra única em 2x). fimAposBaixa: vigência
    // depois de quitar tudo.
    [Theory]
    [InlineData("assinatura", "mensal", "usuario", 1, 27_000, "2026-12-18")]
    [InlineData("assinatura", "mensal", "instalacao", 1, 27_000, "2026-12-18")]
    [InlineData("assinatura", "trimestral", "usuario", 3, 81_000, "2027-02-18")]
    [InlineData("assinatura", "trimestral", "instalacao", 3, 81_000, "2027-02-18")]
    [InlineData("assinatura", "quadrimestral", "usuario", 4, 108_000, "2027-03-18")]
    [InlineData("assinatura", "quadrimestral", "instalacao", 4, 108_000, "2027-03-18")]
    [InlineData("assinatura", "semestral", "usuario", 6, 162_000, "2027-05-18")]
    [InlineData("assinatura", "semestral", "instalacao", 6, 162_000, "2027-05-18")]
    [InlineData("assinatura", "anual", "usuario", 12, 324_000, "2027-11-18")]
    [InlineData("assinatura", "anual", "instalacao", 12, 324_000, "2027-11-18")]
    [InlineData("compra_unica", "", "usuario", 0, 13_500, "9999-12-31")]
    [InlineData("compra_unica", "", "instalacao", 0, 13_500, "9999-12-31")]
    public async Task T171_MatrizMarcoSaida_CicloCompleto(
        string tipo, string periodicidade, string tipoContagem,
        int meses, long valorTitulo, string fimAposBaixaTexto)
    {
        var fimAposBaixa = DateTime.ParseExact(
            fimAposBaixaTexto, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var compraUnica = tipo == "compra_unica";

        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, tipoContagem == "instalacao" ? TipoInstalacao : TipoPeriodo);
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, tipoContagem, quantidade: 3);

        // Cadastro: contrato sobre licença existente (D1), valor
        // calculado no servidor (D4), primeiro título automático
        // na sugestão da D2.
        var contrato = await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: tipo,
            Periodicidade: compraUnica ? null : periodicidade,
            DataInicio: Inicio,
            DiaVencimento: 11,
            PeriodoTesteDias: 7,
            TipoContagem: tipoContagem,
            QuantidadeContratada: 3,
            PrecoUnitarioCentavos: 10_000,
            DescontoPercentual: 10m,
            NumeroParcelas: compraUnica ? 2 : null,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null));

        contrato.TipoContagem.Should().Be(tipoContagem);
        contrato.QuantidadeContratada.Should().Be(3);
        contrato.ValorPeriodoCentavos.Should().Be(
            compraUnica ? 27_000 : valorTitulo);
        contrato.Status.Should().Be("ativo");
        contrato.LicencaProvisoria.Should().Be(compraUnica);

        // Sem baixa, a vigência é só o teste declarado (D2).
        VigenciaFimNoBanco(conn, licenca).Should().Be(FimDoTeste);

        // Título(s) fotografado(s): valor pela fórmula, vencimento
        // do primeiro na data de início, componentes gravados.
        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(compraUnica ? 2 : 1);
        titulos[0].Vencimento.Should().Be(Inicio);
        foreach (var titulo in titulos)
        {
            titulo.ValorCentavos.Should().Be(valorTitulo);
            titulo.SaldoCentavos.Should().Be(valorTitulo);
            titulo.Status.Should().Be("aberto");
            titulo.Tipo.Should().Be(
                compraUnica ? "parcela_compra_unica" : "periodo");
            titulo.QuantidadeFotografada.Should().Be(3);
            titulo.PrecoUnitarioCentavos.Should().Be(10_000);
            titulo.DescontoPercentual.Should().Be(10m);
            if (!compraUnica)
            {
                titulo.MesesFotografados.Should().Be(meses);
            }
        }

        // Baixa manual quita cada título (D5). Na compra única, a
        // vigência só vira definitiva na última parcela.
        foreach (var titulo in titulos)
        {
            var resultado = (await BaixarAsync(
                    vendedor.Cliente, titulo.Id, titulo.ValorCentavos))
                .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
                .Subject.Resultado;
            resultado.QuitouTitulo.Should().BeTrue();
            resultado.Titulo.Status.Should().Be("baixado");
            resultado.Titulo.SaldoCentavos.Should().Be(0);
            if (compraUnica && titulo.Numero < titulos.Count)
            {
                resultado.VigenciaFim.Should().Be(FimDoTeste);
            }
            else
            {
                resultado.VigenciaFim.Should().Be(fimAposBaixa);
            }
        }

        // Vigência estendida em exatamente um período (ou
        // definitiva), gravada na licença.
        VigenciaFimNoBanco(conn, licenca).Should().Be(fimAposBaixa);
        conn.QuerySingle<string>(
            "SELECT status FROM contrato WHERE id = @Id",
            new { Id = contrato.Id })
            .Should().Be(compraUnica ? "encerrado" : "ativo");

        // Quantidade da licença, no detalhe do tipo de contagem,
        // segue a contratada depois do ciclo.
        QuantidadeLicenca(conn, licenca, tipoContagem).Should().Be(3);

        // Trilha completa do ciclo (seção 4.7): criação, vínculo,
        // título, vigência, baixa e quitação — e encerramento na
        // compra única quitada.
        var eventos = conn.Query<string>(
            "SELECT tipo_evento FROM evento_trilha WHERE contrato_id = @Id",
            new { Id = contrato.Id }).ToList();
        eventos.Should().Contain(EventosCiclo);
        if (compraUnica)
        {
            eventos.Should().Contain("encerramento");
        }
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

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, Inicio, valorCentavos,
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

    private static DateTime VigenciaFimNoBanco(
        NpgsqlConnection conn, Guid licencaId)
        => conn.QuerySingle<DateTime>(
            "SELECT data_fim FROM licenca_periodo WHERE licenca_id = @Id",
            new { Id = licencaId });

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

    private static void SemearQuantidadeLicenca(
        NpgsqlConnection conn, Guid licencaId, string tipoContagem,
        int quantidade)
    {
        // Licença existente já tem o detalhe do seu tipo de
        // contagem com o limite técnico que a validação lê.
        var tabela = tipoContagem == "instalacao"
            ? "licenca_instalacao"
            : "licenca_usuarios";
        conn.Execute(
            $"INSERT INTO {tabela} (licenca_id, quantidade_maxima) " +
            "VALUES (@Licenca, @Quantidade)",
            new { Licenca = licencaId, Quantidade = quantidade });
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
