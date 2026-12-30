using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Geração automática do título do próximo período com
/// PostgreSQL real (Fase 3, tarefa 3.1, issue #290; decisões
/// F1/F2). Cobre T3.1.1/T3.1.2 da spec — sem a fatura junto,
/// que é a tarefa 3.4:
///
///   T3.1.1 job gera o próximo título na antecedência gravada
///          (10 e 5 dias, datas exatas), com valor fotografado;
///          rodar duas vezes no mesmo dia não duplica título
///          nem trilha (critério da issue #290);
///   T3.1.2 nunca gera compra única, contrato
///          cancelado/encerrado, período já gerado à mão nem
///          contrato sem primeiro título (escolha D2);
///          inadimplente gera mesmo assim; redução pendente é
///          aplicada igual ao manual, inclusive com a flag
///          desligada; falha de um contrato não derruba o lote.
///
/// Exemplo datado (datas passadas e determinísticas): mensal,
/// início 01/01/2025, vencimento dia 10, 3 x R$ 90,00 =
/// R$ 270,00 por período. O título de fevereiro (período
/// 01/02 a 28/02/2025, vencimento 10/02/2025) nasce em
/// 31/01/2025 com antecedência de 10 dias e em 05/02/2025 com
/// antecedência de 5 — nunca um dia antes disso.
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos
///   demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class GeracaoAutomaticaTituloTests : IDisposable
{
    private static readonly Guid TipoPeriodo = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public GeracaoAutomaticaTituloTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_geracao_automatica_{Guid.NewGuid():N}";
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

    // T3.1.1 — Antecedência de 10 dias (pré-selecionada): em
    // 30/01/2025 faltam 11 dias para 10/02, nada nasce; em
    // 31/01 faltam 10, o título de fevereiro nasce fotografado.
    // O título de janeiro está vencido e aberto (inadimplente)
    // e mesmo assim fevereiro gera (F2). Rodar o job de novo
    // no mesmo dia — e no dia seguinte — não duplica título
    // nem trilha, nem adianta o de março (issue #290).
    [Fact]
    public async Task T311_Antecedencia10_GeraNoDiaExato_RodarDuasVezesNaoDuplica()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);

        // Padrão gravado sem escolha explícita: 10 dias (F2).
        contrato.AntecedenciaGeracaoDias.Should().Be(10);

        var antes = await RodarJobAsync(new DateTime(2025, 1, 30));
        antes.TitulosGerados.Should().Be(0);
        (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle();

        var rodada = await RodarJobAsync(new DateTime(2025, 1, 31));
        rodada.TitulosGerados.Should().Be(1);
        rodada.Falhas.Should().Be(0);

        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        var janeiro = titulos.Single(t => t.Numero == 1);
        janeiro.Status.Should().Be("aberto");
        janeiro.Vencimento.Should().Be(new DateTime(2025, 1, 1));
        janeiro.SaldoCentavos.Should().Be(27_000);

        var fevereiro = titulos.Single(t => t.Numero == 2);
        fevereiro.Tipo.Should().Be("periodo");
        fevereiro.ValorCentavos.Should().Be(27_000);
        fevereiro.QuantidadeFotografada.Should().Be(3);
        fevereiro.PrecoUnitarioCentavos.Should().Be(9_000);
        fevereiro.MesesFotografados.Should().Be(1);
        fevereiro.Vencimento.Should().Be(new DateTime(2025, 2, 10));
        fevereiro.PeriodoInicio.Should().Be(new DateTime(2025, 2, 1));
        fevereiro.PeriodoFim.Should().Be(new DateTime(2025, 2, 28));
        fevereiro.Status.Should().Be("aberto");

        // Trilha do título automático: titulo_gerado com ator
        // sistema e origem automática, na mesma transação.
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = 'titulo_gerado'
                AND ator = 'sistema'
                AND dados_depois->>'Origem' = 'automática'",
            new { Id = contrato.Id }).Should().Be(1);
        conn.QuerySingle<string>(
            @"SELECT descricao FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = 'titulo_gerado'
                AND ator = 'sistema'",
            new { Id = contrato.Id })
            .Should().Contain("gerado automaticamente");

        // Idempotência: segunda rodada no mesmo dia e rodada
        // no dia seguinte são no-op — sem duplicar título nem
        // trilha e sem adiantar março (vence 10/03/2025).
        (await RodarJobAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 2, 1)))
            .TitulosGerados.Should().Be(0);
        (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().HaveCount(2);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = 'titulo_gerado'",
            new { Id = contrato.Id }).Should().Be(2);
    }

    // T3.1.1 — Antecedência de 5 dias escolhida no cadastro:
    // em 31/01 e em 04/02/2025 nada nasce; em 05/02 (faltam 5
    // dias para 10/02) o título de fevereiro nasce.
    [Fact]
    public async Task T311_Antecedencia5_GeraCincoDiasAntes()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, antecedenciaGeracaoDias: 5);
        contrato.AntecedenciaGeracaoDias.Should().Be(5);

        (await RodarJobAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 2, 4)))
            .TitulosGerados.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 2, 5)))
            .TitulosGerados.Should().Be(1);

        var titulos = await TitulosDoContratoAsync(
            vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        var fevereiro = titulos.Single(t => t.Numero == 2);
        fevereiro.Vencimento.Should().Be(new DateTime(2025, 2, 10));
        fevereiro.ValorCentavos.Should().Be(27_000);
    }

    // F2 — Antecedência fora de {5, 10} é recusada no cadastro
    // (nada gravado) e pelo CHECK da V020 no banco.
    [Fact]
    public async Task AntecedenciaForaDeCincoOuDez_Recusada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        foreach (var invalida in new[] { 0, 7, 15 })
        {
            var licenca = SemearLicenca(conn, vendedor);
            var resultado = await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca,
                antecedenciaGeracaoDias: invalida));
            var erros = resultado.Should()
                .BeOfType<CriarContratoResult.Invalido>().Subject.Erros;
            erros.Should().Contain(e => e.Contains("5 ou 10", StringComparison.Ordinal));
        }
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM contrato WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(0);

        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var atualizar = () => conn.Execute(
            @"UPDATE contrato SET antecedencia_geracao_dias = 7
              WHERE id = @Id",
            new { Id = contrato.Id });
        atualizar.Should().Throw<PostgresException>();
    }

    // T3.1.2 — Título gerado à mão pelo botão (D3), com
    // vencimento escolhido pelo vendedor, é respeitado: o job
    // não duplica o período, não sobrescreve o vencimento e
    // não adianta o período seguinte. Quando chega a
    // antecedência de março, março nasce normalmente.
    [Fact]
    public async Task T312_TituloManual_NaoDuplicaNemSobrescreve()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);

        var manual = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2025, 2, 15)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        manual.Numero.Should().Be(2);
        manual.Vencimento.Should().Be(new DateTime(2025, 2, 15));

        (await RodarJobAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(0);

        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        titulos.Single(t => t.Numero == 2).Vencimento
            .Should().Be(new DateTime(2025, 2, 15));

        // 28/02/2025: faltam 10 dias para o vencimento de
        // março (10/03) — o job volta a gerar, um período só.
        (await RodarJobAsync(new DateTime(2025, 2, 28)))
            .TitulosGerados.Should().Be(1);
        var titulosDepois = await TitulosDoContratoAsync(
            vendedor.Cliente, contrato.Id);
        titulosDepois.Should().HaveCount(3);
        var marco = titulosDepois.Single(t => t.Numero == 3);
        marco.PeriodoInicio.Should().Be(new DateTime(2025, 3, 1));
        marco.Vencimento.Should().Be(new DateTime(2025, 3, 10));
    }

    // T3.1.2 — Nunca gera: compra única (parcelas já nascem na
    // venda), contrato cancelado, contrato encerrado e
    // assinatura ainda sem primeiro título (escolha manual da
    // D2 — o job cuida dos seguintes, não do primeiro).
    [Fact]
    public async Task T312_NuncaGera_CompraUnicaCanceladoEncerradoSemPrimeiro()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        var compraUnica = (await CriarContratoAsync(Comando(
                vendedor.Cliente, SemearLicenca(conn, vendedor),
                tipo: "compra_unica", periodicidade: null,
                numeroParcelas: 3)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
        var cancelado = await CriarContratoMensalAsync(conn, vendedor);
        var encerrado = await CriarContratoMensalAsync(conn, vendedor);
        var semPrimeiro = await CriarContratoMensalAsync(
            conn, vendedor, gerarPrimeiroTituloAutomatico: false);
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' WHERE id = @Id",
            new { Id = cancelado.Id });
        conn.Execute(
            "UPDATE contrato SET status = 'encerrado' WHERE id = @Id",
            new { Id = encerrado.Id });

        var rodada = await RodarJobAsync(new DateTime(2025, 1, 31));
        rodada.TitulosGerados.Should().Be(0);
        rodada.Falhas.Should().Be(0);

        // Compra única continua só com as 3 parcelas da venda;
        // os demais continuam com o que já tinham.
        (await TitulosDoContratoAsync(vendedor.Cliente, compraUnica.Id))
            .Should().HaveCount(3);
        (await TitulosDoContratoAsync(vendedor.Cliente, cancelado.Id))
            .Should().ContainSingle();
        (await TitulosDoContratoAsync(vendedor.Cliente, encerrado.Id))
            .Should().ContainSingle();
        (await TitulosDoContratoAsync(vendedor.Cliente, semPrimeiro.Id))
            .Should().BeEmpty();
    }

    // T3.1.2 — Redução de quantidade pendente (1.5/D6) é
    // aplicada na geração automática igual à manual: o título
    // nasce fotografado com a quantidade reduzida, o contrato
    // e o limite da licença caem, e a trilha registra a
    // redução com origem automática.
    [Fact]
    public async Task T312_ReducaoPendente_AplicadaNaGeracaoAutomatica()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, quantidade: 5);
        conn.Execute(
            "UPDATE contrato SET quantidade_pendente = 2 WHERE id = @Id",
            new { Id = contrato.Id });

        (await RodarJobAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(1);

        var fevereiro = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Single(t => t.Numero == 2);
        fevereiro.QuantidadeFotografada.Should().Be(2);
        fevereiro.ValorCentavos.Should().Be(18_000);

        conn.QuerySingle<int>(
            "SELECT quantidade_contratada FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().Be(2);
        conn.QuerySingleOrDefault<int?>(
            "SELECT quantidade_pendente FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().BeNull();
        conn.QuerySingle<int>(
            @"SELECT quantidade_maxima FROM licenca_usuarios
              WHERE licenca_id = @Licenca",
            new { Licenca = contrato.LicencaId }).Should().Be(2);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = 'reducao'
                AND ator = 'sistema'
                AND dados_depois->>'Origem' = 'automática'",
            new { Id = contrato.Id }).Should().Be(1);
    }

    // F1 sem controle de flag: vendedor com
    // modulo_financeiro_ativo=false entra na varredura
    // igual aos outros.
    [Fact]
    public async Task FlagDesligada_GeraIgual_OutroVendedorTambem()
    {
        using var conn = Abrir();
        var ligado = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var desligado = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var contratoLigado = await CriarContratoMensalAsync(conn, ligado);
        var contratoDesligado = await CriarContratoMensalAsync(conn, desligado);
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = desligado.Cliente });

        // Sem controle de flag: o job gera também para o
        // vendedor com modulo_financeiro_ativo=false.
        var rodada = await RodarJobAsync(new DateTime(2025, 1, 31));
        rodada.TitulosGerados.Should().Be(2);
        rodada.ContratosVarridos.Should().Be(2);

        (await TitulosDoContratoAsync(ligado.Cliente, contratoLigado.Id))
            .Should().HaveCount(2);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM titulo WHERE contrato_id = @Id",
            new { Id = contratoDesligado.Id }).Should().Be(2);
    }

    // Dia de vencimento 31 em mês curto: o vencimento de
    // fevereiro cai no último dia (28/02/2025), como no
    // manual, e a antecedência conta desse dia — gera em
    // 18/02/2025, não em 17/02.
    [Fact]
    public async Task Dia31_MesCurto_VencimentoNoUltimoDia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, diaVencimento: 31);

        (await RodarJobAsync(new DateTime(2025, 2, 17)))
            .TitulosGerados.Should().Be(0);
        (await RodarJobAsync(new DateTime(2025, 2, 18)))
            .TitulosGerados.Should().Be(1);

        var fevereiro = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Single(t => t.Numero == 2);
        fevereiro.Vencimento.Should().Be(new DateTime(2025, 2, 28));
    }

    // Falha em um contrato não derruba o lote (spec 3.1): o
    // contrato com preço zerado falha isolado, o outro gera, e
    // o resumo registra a falha. Lote pequeno (1 por vez)
    // também prova a varredura por cursor.
    [Fact]
    public async Task FalhaEmUmContrato_NaoDerrubaOLote()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var quebrado = await CriarContratoMensalAsync(conn, vendedor);
        var bom = await CriarContratoMensalAsync(conn, vendedor);
        conn.Execute(
            @"UPDATE contrato SET preco_unitario_centavos = 0
              WHERE id = @Id",
            new { Id = quebrado.Id });

        var rodada = await RodarJobAsync(
            new DateTime(2025, 1, 31), tamanhoLote: 1);
        rodada.ContratosVarridos.Should().Be(2);
        rodada.TitulosGerados.Should().Be(1);
        rodada.Falhas.Should().Be(1);

        (await TitulosDoContratoAsync(vendedor.Cliente, bom.Id))
            .Should().HaveCount(2);
        (await TitulosDoContratoAsync(vendedor.Cliente, quebrado.Id))
            .Should().ContainSingle();
    }

    private async Task<GeracaoAutomaticaTitulosResultado> RodarJobAsync(
        DateTime dataReferencia, int tamanhoLote = 100)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new GeracaoAutomaticaTitulosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<GeracaoAutomaticaTitulosService>.Instance,
            tamanhoLote);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<Application.Financeiro.Results.ContratoDetalheResult>
        CriarContratoMensalAsync(
            NpgsqlConnection conn, VendedorSemeado vendedor,
            int quantidade = 3,
            int diaVencimento = 10,
            int? antecedenciaGeracaoDias = null,
            bool gerarPrimeiroTituloAutomatico = true)
    {
        var resultado = await CriarContratoAsync(Comando(
            vendedor.Cliente, SemearLicenca(conn, vendedor),
            quantidade: quantidade,
            diaVencimento: diaVencimento,
            antecedenciaGeracaoDias: antecedenciaGeracaoDias,
            gerarPrimeiroTituloAutomatico: gerarPrimeiroTituloAutomatico));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;
    }

    private async Task<CriarContratoResult> CriarContratoAsync(
        CriarContratoCommand comando)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(comando);
    }

    private static CriarContratoCommand Comando(
        Guid vendedor, Guid licenca,
        string tipo = "assinatura", string? periodicidade = "mensal",
        int quantidade = 3, int diaVencimento = 10,
        int? numeroParcelas = null,
        int? antecedenciaGeracaoDias = null,
        bool gerarPrimeiroTituloAutomatico = true) => new(
        IdCliente: vendedor,
        IdUsuario: null,
        LicencaId: licenca,
        Tipo: tipo,
        Periodicidade: periodicidade,
        DataInicio: new DateTime(2025, 1, 1),
        DiaVencimento: diaVencimento,
        PeriodoTesteDias: 7,
        TipoContagem: "usuario",
        QuantidadeContratada: quantidade,
        PrecoUnitarioCentavos: 9_000,
        DescontoPercentual: 0,
        NumeroParcelas: numeroParcelas,
        ReferenciaFiscal: null,
        GerarPrimeiroTituloAutomatico: gerarPrimeiroTituloAutomatico,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: "proximo_titulo",
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        Regua: null,
        AntecedenciaGeracaoDias: antecedenciaGeracaoDias);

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

    private async Task<IReadOnlyList<Application.Financeiro.Results.TituloResult>>
        TitulosDoContratoAsync(Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloFinanceiroAtivo)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Flag)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Flag = moduloFinanceiroAtivo,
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

    private static string ReplaceDatabase(string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = newDatabase,
        };
        return builder.ConnectionString;
    }
}
