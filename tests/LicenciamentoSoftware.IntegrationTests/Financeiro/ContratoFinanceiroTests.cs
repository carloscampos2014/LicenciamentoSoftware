using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Cadastro de contrato de ponta a ponta com PostgreSQL real
/// (tarefas 1.1/1.2, migration V013):
///   T1.1.1 contrato nas seis periodicidades, ciclo por extenso;
///   T1.1.3 régua e escolhas gravadas, trilha na mesma transação,
///          licença de outro vendedor invisível, licença de contrato
///          cancelado rejeitada (um contrato por licença, D1);
///   T1.2.1 valor gravado é o da fórmula D4;
///   T1.2.2 título fotografado não muda com preço novo do contrato;
///   T1.3.1 um título por período, numerado, vencimento do vendedor;
///   T1.3.2 gerar duas vezes não duplica; cancelado não gera;
///   T1.3.3 compra única: um título ou um por parcela, provisória;
///   T1.3.4 situação exibida a_vencer/vencido sem gravar status;
///   conta com modulo_financeiro_ativo=false cria e lista
///          contrato normalmente (flag sem uso, sempre disponível).
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos demais
///   testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class ContratoFinanceiroTests : IDisposable
{
    private static readonly Guid TipoPeriodo = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ContratoFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_contrato_{Guid.NewGuid():N}";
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

    // T1.1.1 + T1.2.1 — As seis periodicidades cadastram e o valor
    // gravado é quantidade x unitário x meses (sem desconto aqui).
    [Fact]
    public async Task T111_SeisPeriodicidades_ValorGravadoPelaFormula()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        var casos = new (string Tipo, string? Periodicidade, long ValorEsperado)[]
        {
            ("assinatura", "mensal", 20_000),
            ("assinatura", "trimestral", 60_000),
            ("assinatura", "quadrimestral", 80_000),
            ("assinatura", "semestral", 120_000),
            ("assinatura", "anual", 240_000),
            ("compra_unica", null, 20_000),
        };

        foreach (var (tipo, periodicidade, valorEsperado) in casos)
        {
            var licenca = SemearLicenca(conn, vendedor);
            var resultado = await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, tipo, periodicidade,
                quantidade: 2, precoUnitarioCentavos: 10_000));

            var sucesso = resultado.Should()
                .BeOfType<CriarContratoResult.Sucesso>().Subject;
            sucesso.Contrato.ValorPeriodoCentavos.Should().Be(valorEsperado);
            sucesso.Contrato.TipoContagem.Should().Be("usuario");
        }

        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM contrato WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(6);

        // Ciclo por extenso do quadrimestral (tarefa 1.1).
        var lista = await new ListarContratosHandler(
                new ContratoRepository(new DbConnectionFactory(_connectionString)))
            .HandleAsync(new Application.Financeiro.Queries.ListarContratosQuery
            {
                IdCliente = vendedor.Cliente,
                Periodicidade = "quadrimestral",
            });
        var pagina = lista.Should().BeOfType<ListarContratosResult.Sucesso>()
            .Subject.Pagina;
        pagina.Itens.Should().ContainSingle()
            .Which.CicloPorExtenso.Should()
            .Be("a cada 4 meses, 3 cobranças por ano");
    }

    // T1.1.3 — Régua do contrato, escolhas do vendedor e trilha
    // gravados; segundo contrato na mesma licença rejeitado mesmo
    // após cancelamento; licença de outro vendedor invisível.
    [Fact]
    public async Task T113_ReguaEscolhasTrilhaEUmContratoPorLicenca()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);

        var resultado = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "anual",
            quantidade: 5, precoUnitarioCentavos: 5_000,
            descontoPercentual: 10m));
        var contrato = resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;

        // T1.2.1: 5 x R$ 50 x 12 com 10% = R$ 2.700,00 gravados.
        contrato.ValorPeriodoCentavos.Should().Be(270_000);
        contrato.PrecoUnitarioCentavos.Should().Be(5_000);
        contrato.DescontoPercentual.Should().Be(10m);

        // Régua do contrato gravada a partir da sugestão anual (0.1).
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM configuracao_regua
              WHERE contrato_id = @Id AND dias_ate_suspensao = 60",
            new { Id = contrato.Id }).Should().Be(1);

        // Escolhas 0.2/0.3/0.4 e D2 gravadas no contrato.
        conn.QuerySingle<string>(
            "SELECT politica_pos_quitacao FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().Be("fim_vigencia_anterior");
        conn.QuerySingle<bool>(
            "SELECT gerar_primeiro_titulo_automatico FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().BeTrue();

        // Trilha: criação + vínculo + primeiro título automático
        // (D2) + fatura do título (3.4) + vigência inicial
        // derivada (1.4/T1.4.4: início + teste declarado), na
        // mesma transação.
        var eventos = conn.Query<string>(
            "SELECT tipo_evento FROM evento_trilha WHERE contrato_id = @Id ORDER BY criado_em",
            new { Id = contrato.Id }).ToList();
        // Mesma transação = mesmo criado_em; a ordem entre eles
        // não é garantida, o conjunto é.
        eventos.Should().BeEquivalentTo(
            "criacao", "vinculo_licenca", "titulo_gerado",
            "fatura_emitida", "vigencia");

        // Segundo contrato na mesma licença: rejeitado (D1).
        (await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", "mensal")))
            .Should().BeOfType<CriarContratoResult.LicencaJaVinculada>();

        // Mesmo com o contrato cancelado, a licença não aceita outro.
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' WHERE id = @Id",
            new { Id = contrato.Id });
        (await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", "mensal")))
            .Should().BeOfType<CriarContratoResult.LicencaJaVinculada>();

        // Licença de outro vendedor: invisível.
        var outro = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licencaOutro = SemearLicenca(conn, outro);
        (await CriarContratoAsync(Comando(
                vendedor.Cliente, licencaOutro, "assinatura", "mensal")))
            .Should().BeOfType<CriarContratoResult.LicencaNaoEncontrada>();
    }

    // Teste-chave: a coluna modulo_financeiro_ativo continua
    // no banco, mas não manda mais — conta antiga com false
    // cria e lista contrato como qualquer outra.
    [Fact]
    public async Task ContaComFlagDesligada_CriaEListaContratoComSucesso()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: false);
        var licenca = SemearLicenca(conn, vendedor);

        var resultado = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal"));

        var contrato = resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM contrato WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(1);

        var lista = await new ListarContratosHandler(
                new ContratoRepository(new DbConnectionFactory(_connectionString)))
            .HandleAsync(new Application.Financeiro.Queries.ListarContratosQuery
            {
                IdCliente = vendedor.Cliente,
            });
        lista.Should().BeOfType<ListarContratosResult.Sucesso>()
            .Subject.Pagina.Itens.Should().ContainSingle()
            .Which.Id.Should().Be(contrato.Id);
    }


    // T1.3.1 — Recorrente: primeiro título automático ao salvar
    // (D2), um por período, numerado, com período de referência;
    // próximo título com vencimento escolhido pelo vendedor (D3),
    // fora do dia do contrato.
    [Fact]
    public async Task T131_UmTituloPorPeriodo_VencimentoDoVendedor()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);

        var contrato = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", "mensal",
                quantidade: 2, precoUnitarioCentavos: 10_000)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;

        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        var primeiro = titulos.Should().ContainSingle().Subject;
        primeiro.Numero.Should().Be(1);
        primeiro.Tipo.Should().Be("periodo");
        primeiro.ValorCentavos.Should().Be(20_000);
        primeiro.SaldoCentavos.Should().Be(20_000);
        primeiro.Vencimento.Should().Be(new DateTime(2026, 12, 11));
        primeiro.PeriodoInicio.Should().Be(new DateTime(2026, 12, 11));
        primeiro.PeriodoFim.Should().Be(new DateTime(2027, 1, 10));
        primeiro.Status.Should().Be("aberto");

        // Vendedor escolhe vencimento fora do dia do contrato (11).
        var gerado = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2027, 1, 20)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        gerado.Numero.Should().Be(2);
        gerado.Vencimento.Should().Be(new DateTime(2027, 1, 20));
        gerado.PeriodoInicio.Should().Be(new DateTime(2027, 1, 11));
        gerado.PeriodoFim.Should().Be(new DateTime(2027, 2, 10));

        // Trilha tem um titulo_gerado por título.
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = 'titulo_gerado'",
            new { Id = contrato.Id }).Should().Be(2);
    }

    // T1.3.2 — Gerar próximo duas vezes gera períodos em sequência,
    // um por vez, sem duplicar; unicidade (contrato, período) no
    // banco rejeita duplicata; contrato cancelado não gera; com
    // primeiro título manual, nada nasce ao salvar (D2).
    [Fact]
    public async Task T132_NaoDuplicaPeriodo_CanceladoNaoGera_ManualNaoNasce()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);

        var contrato = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", "trimestral",
                gerarPrimeiroTituloAutomatico: false)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;

        // D2 manual: nenhum título ao salvar.
        (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().BeEmpty();

        var primeiro = (await GerarProximoAsync(vendedor.Cliente, contrato.Id))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        primeiro.PeriodoInicio.Should().Be(new DateTime(2026, 12, 11));
        primeiro.PeriodoFim.Should().Be(new DateTime(2027, 3, 10));

        var segundo = (await GerarProximoAsync(vendedor.Cliente, contrato.Id))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        segundo.Numero.Should().Be(2);
        segundo.PeriodoInicio.Should().Be(new DateTime(2027, 3, 11));

        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        titulos.Select(t => t.PeriodoInicio).Should().OnlyHaveUniqueItems();

        // Unicidade no banco: duplicar o período é rejeitado.
        var duplicar = () => conn.Execute(
            @"INSERT INTO titulo
                  (contrato_id, numero, tipo, valor_centavos, vencimento,
                   periodo_inicio, periodo_fim)
              VALUES (@Contrato, 99, 'periodo', 1000, '2027-03-11',
                      '2027-03-11', '2027-06-10')",
            new { Contrato = contrato.Id });
        duplicar.Should().Throw<PostgresException>()
            .Which.SqlState.Should().Be("23505");

        // Contrato cancelado não gera título.
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' WHERE id = @Id",
            new { Id = contrato.Id });
        (await GerarProximoAsync(vendedor.Cliente, contrato.Id))
            .Should().BeOfType<GerarProximoTituloResult.Invalido>();
        (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().HaveCount(2);
    }

    // T1.3.3 — Compra única: um título só; parcelada: um por
    // parcela, soma = total, resto na primeira (D4), vencimentos
    // mensais e licença provisória até a última quitação.
    [Fact]
    public async Task T133_CompraUnica_UmTituloOuParcelasProvisoria()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        // À vista: um título só, sem próximo título.
        var licencaVista = SemearLicenca(conn, vendedor);
        var vista = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licencaVista, "compra_unica", null,
                quantidade: 2, precoUnitarioCentavos: 10_000,
                numeroParcelas: 1)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
        var titulosVista = await TitulosDoContratoAsync(vendedor.Cliente, vista.Id);
        titulosVista.Should().ContainSingle()
            .Which.ValorCentavos.Should().Be(20_000);
        vista.LicencaProvisoria.Should().BeTrue();
        (await GerarProximoAsync(vendedor.Cliente, vista.Id))
            .Should().BeOfType<GerarProximoTituloResult.Invalido>();

        // Parcelada: 3 parcelas de um total ímpar, resto na primeira.
        var licencaParcelada = SemearLicenca(conn, vendedor);
        var parcelada = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licencaParcelada, "compra_unica", null,
                quantidade: 1, precoUnitarioCentavos: 10_001,
                numeroParcelas: 3)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
        var parcelas = await TitulosDoContratoAsync(
            vendedor.Cliente, parcelada.Id);
        parcelas.Should().HaveCount(3);
        parcelas.Select(t => t.Numero).Should().Equal(1, 2, 3);
        parcelas.Should().OnlyContain(t => t.Tipo == "parcela_compra_unica");
        parcelas.Sum(t => t.ValorCentavos).Should().Be(10_001);
        parcelas[0].ValorCentavos.Should().Be(3_335);
        parcelas[0].Vencimento.Should().Be(new DateTime(2026, 12, 11));
        parcelas[1].Vencimento.Should().Be(new DateTime(2027, 1, 11));
        parcelas[2].Vencimento.Should().Be(new DateTime(2027, 2, 11));
        parcelada.LicencaProvisoria.Should().BeTrue();

        // Assinatura nunca é provisória por este critério.
        var licencaAssinatura = SemearLicenca(conn, vendedor);
        var assinatura = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licencaAssinatura, "assinatura", "mensal")))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
        assinatura.LicencaProvisoria.Should().BeFalse();
    }

    // T1.3.4 — Situação exibida calculada da data: futuro é
    // a_vencer, passado é vencido, status gravado continua aberto
    // e nenhum caminho grava "renegociado" nesta fase.
    [Fact]
    public async Task T134_SituacaoExibidaCalculadaDaData()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);

        var contrato = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", "mensal",
                gerarPrimeiroTituloAutomatico: false)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;

        var vencido = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2020, 1, 10)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        vencido.SituacaoExibida.Should().Be("vencido");
        vencido.Status.Should().Be("aberto");

        var aVencer = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2099, 1, 10)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        aVencer.SituacaoExibida.Should().Be("a_vencer");
        aVencer.Status.Should().Be("aberto");

        // Filtro pela situação exibida confere com o gravado.
        var repo = new ContratoRepository(new DbConnectionFactory(_connectionString));
        var paginaVencidos = await repo.ListarTitulosAsync(
            vendedor.Cliente, "vencido", null, contrato.Id, 1, 20);
        paginaVencidos.Itens.Should().ContainSingle()
            .Which.Id.Should().Be(vencido.Id);
        var paginaAVencer = await repo.ListarTitulosAsync(
            vendedor.Cliente, "a_vencer", null, contrato.Id, 1, 20);
        paginaAVencer.Itens.Should().ContainSingle()
            .Which.Id.Should().Be(aVencer.Id);

        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM titulo WHERE status = 'renegociado'")
            .Should().Be(0);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM titulo
              WHERE contrato_id = @Id AND status = 'aberto'",
            new { Id = contrato.Id }).Should().Be(2);
    }

    // T1.2.2 — Título fotografado não muda quando preço/desconto
    // do contrato mudam depois; o próximo título já nasce com os
    // componentes novos. Anual mostra o desconto equivalente.
    [Fact]
    public async Task T122_TituloFotografadoNaoMudaComPrecoNovo()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);

        var contrato = (await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", "anual",
                quantidade: 5, precoUnitarioCentavos: 5_000,
                descontoPercentual: 10m)))
            .Should().BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;

        var primeiro = (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        // 5 x R$ 50 x 12 com 10% = R$ 2.700,00 fotografados.
        primeiro.ValorCentavos.Should().Be(270_000);
        primeiro.QuantidadeFotografada.Should().Be(5);
        primeiro.PrecoUnitarioCentavos.Should().Be(5_000);
        primeiro.MesesFotografados.Should().Be(12);
        primeiro.DescontoPercentual.Should().Be(10m);

        // Preço e desconto do contrato mudam (edição é tarefa
        // futura; aqui direto no banco para provar a fotografia).
        conn.Execute(
            @"UPDATE contrato
              SET preco_unitario_centavos = 9_000, desconto_percentual = 0
              WHERE id = @Id",
            new { Id = contrato.Id });

        var relido = (await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        relido.ValorCentavos.Should().Be(270_000);
        relido.PrecoUnitarioCentavos.Should().Be(5_000);
        relido.DescontoPercentual.Should().Be(10m);

        // O próximo título nasce com os componentes vigentes.
        var segundo = (await GerarProximoAsync(vendedor.Cliente, contrato.Id))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        segundo.ValorCentavos.Should().Be(5 * 9_000 * 12);
        segundo.PrecoUnitarioCentavos.Should().Be(9_000);
        segundo.DescontoPercentual.Should().Be(0m);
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
        Guid vendedor, Guid licenca, string tipo, string? periodicidade,
        int quantidade = 1, long precoUnitarioCentavos = 10_000,
        decimal descontoPercentual = 0,
        bool gerarPrimeiroTituloAutomatico = true,
        int? numeroParcelas = null,
        DateTime? dataInicio = null,
        int diaVencimento = 11) => new(
        IdCliente: vendedor,
        IdUsuario: null,
        LicencaId: licenca,
        Tipo: tipo,
        Periodicidade: periodicidade,
        DataInicio: dataInicio ?? new DateTime(2026, 12, 11),
        DiaVencimento: diaVencimento,
        PeriodoTesteDias: 7,
        TipoContagem: "usuario",
        QuantidadeContratada: quantidade,
        PrecoUnitarioCentavos: precoUnitarioCentavos,
        DescontoPercentual: descontoPercentual,
        NumeroParcelas: numeroParcelas
            ?? (tipo == "compra_unica" ? 3 : null),
        ReferenciaFiscal: null,
        GerarPrimeiroTituloAutomatico: gerarPrimeiroTituloAutomatico,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: "proximo_titulo",
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        Regua: null);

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
        // Cliente final novo a cada licença: o schema só permite uma
        // licença ativa por (cliente, cliente_final, aplicativo).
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
