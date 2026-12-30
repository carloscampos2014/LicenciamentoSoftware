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
/// Fatura gerada a partir do título com PostgreSQL real
/// (Fase 3, tarefa 3.4, issue #293; decisões F4/F5).
/// Cobre T3.4.1 da spec:
///
///   numeração mês/ano da competência/documento do
///   vendedor/sequência contínua (exemplo exato
///   02/2027/12345678000190/00042), fotografia imutável
///   com a regra de encargos declarada (F4), fatura junto
///   com o título automático e manual, substituta ligada
///   na renegociação com a original intacta, título
///   antigo sob demanda sem retroativo em massa,
///   idempotência, sequência sem duplicata sob
///   concorrência/rollback, status derivado e
///   isolamento entre vendedores.
///
/// Sem PDF nem link público aqui: PDF anexado/baixável é
/// a tarefa 3.5 (F4/F6). Datas passadas e
/// determinísticas, salvo o exemplo de 2027 da spec.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection.
/// </summary>
[Trait("Category", "Integration")]
public class FaturaTituloTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public FaturaTituloTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_fatura_{Guid.NewGuid():N}";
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

    // T3.4.1 — Título manual nasce com a fatura dele:
    // janeiro 01/2025/<doc>/00001, fevereiro
    // 02/2025/<doc>/00002, fotografia completa (emissor,
    // cliente final, item 3 x R$ 90,00, período,
    // vencimento, multa 2% e juros 1% declarados). Mudar
    // preço, documento e encargos depois não altera a
    // fatura emitida; o título de março nasce com os
    // dados novos e a sequência continua.
    [Fact]
    public async Task T341_NumeracaoFotografiaImutavelESequenciaContinua()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);

        var fevereiro = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id,
                new DateTime(2025, 2, 10)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        fevereiro.FaturaNumero.Should()
            .Be("02/2025/12345678000190/00002");

        var faturas = await FaturasAsync(vendedor.Cliente);
        faturas.Should().HaveCount(2);
        var faturaFevereiro = faturas.Single(f => f.Sequencia == 2);
        faturaFevereiro.Numero.Should()
            .Be("02/2025/12345678000190/00002");
        faturaFevereiro.CompetenciaMes.Should().Be(2);
        faturaFevereiro.CompetenciaAno.Should().Be(2025);
        faturaFevereiro.EmissorNome.Should().Be("Vendedor Teste");
        faturaFevereiro.EmissorDocumento.Should()
            .Be("12345678000190");
        faturaFevereiro.ClienteFinalNome.Should()
            .Be("Cliente Final Teste");
        faturaFevereiro.ItemDescricao.Should()
            .Be("Aplicação Teste");
        faturaFevereiro.Quantidade.Should().Be(3);
        faturaFevereiro.PrecoUnitarioCentavos.Should().Be(9_000);
        faturaFevereiro.Meses.Should().Be(1);
        faturaFevereiro.DescontoPercentual.Should().Be(0m);
        faturaFevereiro.ValorCentavos.Should().Be(27_000);
        faturaFevereiro.PeriodoInicio.Should()
            .Be(new DateTime(2025, 2, 1));
        faturaFevereiro.PeriodoFim.Should()
            .Be(new DateTime(2025, 2, 28));
        faturaFevereiro.Vencimento.Should()
            .Be(new DateTime(2025, 2, 10));
        faturaFevereiro.MultaPercentual.Should().Be(2m);
        faturaFevereiro.JurosMensalPercentual.Should().Be(1m);
        faturaFevereiro.Status.Should().Be("vencida");

        // Preço, documento e encargos mudam depois da
        // emissão: a fotografia de fevereiro não muda.
        conn.Execute(
            @"UPDATE contrato
              SET preco_unitario_centavos = 12000,
                  desconto_percentual = 10
              WHERE id = @Id",
            new { Id = contrato.Id });
        conn.Execute(
            @"UPDATE cliente
              SET razao_social = 'Vendedor Novo Nome',
                  numero_inscricao = '98765432000110'
              WHERE id = @Id",
            new { Id = vendedor.Cliente });
        conn.Execute(
            @"UPDATE configuracao_regua
              SET multa_percentual = 5,
                  juros_mensal_percentual = 3
              WHERE contrato_id = @Id",
            new { Id = contrato.Id });

        var relida = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Sequencia == 2);
        relida.Numero.Should().Be("02/2025/12345678000190/00002");
        relida.EmissorNome.Should().Be("Vendedor Teste");
        relida.PrecoUnitarioCentavos.Should().Be(9_000);
        relida.ValorCentavos.Should().Be(27_000);
        relida.MultaPercentual.Should().Be(2m);
        relida.JurosMensalPercentual.Should().Be(1m);

        // Título novo, fatura nova: março usa preço,
        // desconto, documento e encargos novos, com a
        // sequência contínua (00003, sem reiniciar no mês).
        var marco = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id,
                new DateTime(2025, 3, 10)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        marco.FaturaNumero.Should()
            .Be("03/2025/98765432000110/00003");
        var faturaMarco = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Sequencia == 3);
        faturaMarco.ValorCentavos.Should().Be(32_400);
        faturaMarco.MultaPercentual.Should().Be(5m);
        faturaMarco.JurosMensalPercentual.Should().Be(3m);
    }

    // Exemplo exato da decisão F5: título de
    // fevereiro/2027 de R$ 270,00 com a sequência em 41
    // emite 02/2027/12345678000190/00042. Emitir de novo
    // devolve a mesma fatura, sem número novo nem trilha
    // duplicada (idempotência).
    [Fact]
    public async Task T341_ExemploF5_NumeroExatoEIdempotencia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, SemearLicenca(conn, vendedor),
            inicio: new DateTime(2027, 2, 1), diaVencimento: 10,
            gerarPrimeiroTituloAutomatico: false));

        // Título antigo (sem fatura) + sequência já em 41.
        var titulo = SemearTituloAntigo(
            conn, contrato.Id, numero: 1,
            periodoInicio: new DateTime(2027, 2, 1),
            vencimento: new DateTime(2027, 2, 10));
        var tituloDummy = SemearTituloAntigo(
            conn, contrato.Id, numero: 2, tipo: "pro_rata",
            periodoInicio: null,
            vencimento: new DateTime(2027, 1, 10));
        SemearFatura(
            conn, vendedor.Cliente, contrato.Id, tituloDummy,
            sequencia: 41,
            numero: "01/2027/12345678000190/00041");

        var emitida = (await EmitirAsync(vendedor.Cliente, titulo))
            .Should().BeOfType<EmitirFaturaResult.Sucesso>()
            .Subject.Fatura;
        emitida.Numero.Should()
            .Be("02/2027/12345678000190/00042");
        emitida.Sequencia.Should().Be(42);
        emitida.ValorCentavos.Should().Be(27_000);
        emitida.Status.Should().Be("a_vencer");

        var deNovo = (await EmitirAsync(vendedor.Cliente, titulo))
            .Should().BeOfType<EmitirFaturaResult.Sucesso>()
            .Subject.Fatura;
        deNovo.Id.Should().Be(emitida.Id);
        deNovo.Numero.Should().Be(emitida.Numero);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM fatura WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(2);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE titulo_id = @Id
                AND tipo_evento = 'fatura_emitida'",
            new { Id = titulo }).Should().Be(1);
    }

    // Job automático (3.1) gera título e fatura juntos na
    // antecedência; rodar de novo não duplica título,
    // fatura nem trilha. A competência de fevereiro vale
    // mesmo com a geração em 31/01.
    [Fact]
    public async Task T341_TituloAutomatico_NasceComFatura_RodarDuasVezesNaoDuplica()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);

        (await RodarJobAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(1);
        (await RodarJobAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(0);

        var faturas = await FaturasAsync(vendedor.Cliente);
        faturas.Should().HaveCount(2);
        faturas.Single(f => f.Sequencia == 2).Numero
            .Should().Be("02/2025/12345678000190/00002");
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_emitida'
                AND ator = 'sistema'",
            new { Id = contrato.Id }).Should().Be(1);
    }

    // Renegociação gera substituta com número novo ligada
    // à original; a original fica imutável e consta
    // renegociada, substituída pela nova. Parcelamento
    // gera uma substituta por parcela, todas ligadas à
    // original.
    [Fact]
    public async Task T341_Renegociacao_SubstitutaLigadaOriginalIntacta()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        // 20 dias de atraso: R$ 270,00 + multa R$ 5,40 +
        // juros R$ 1,80 = R$ 277,20 (exemplo E4).
        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2025, 2, 20),
                new DateTime(2025, 1, 21)))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.TitulosAcordo.Should().ContainSingle()
            .Subject.FaturaNumero.Should()
            .Be("01/2025/12345678000190/00002");

        var faturas = await FaturasAsync(vendedor.Cliente);
        faturas.Should().HaveCount(2);
        var original = faturas.Single(f => f.Sequencia == 1);
        original.ValorCentavos.Should().Be(27_000);
        original.Status.Should().Be("renegociada");
        original.SubstituidaPorNumero.Should()
            .Be("01/2025/12345678000190/00002");
        var substituta = faturas.Single(f => f.Sequencia == 2);
        substituta.FaturaOrigemId.Should().Be(original.Id);
        substituta.FaturaOrigemNumero.Should().Be(original.Numero);
        substituta.ValorCentavos.Should().Be(27_720);
        substituta.Vencimento.Should().Be(new DateTime(2025, 2, 20));
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_substituta'",
            new { Id = contrato.Id }).Should().Be(1);

        // Parcelamento: duas substitutas ligadas à mesma
        // original, sequência contínua.
        var contrato2 = await CriarContratoMensalAsync(conn, vendedor);
        var titulo2 = (await TitulosAsync(vendedor.Cliente, contrato2.Id))
            .Should().ContainSingle().Subject;
        await RenegociarAsync(
            vendedor.Cliente, titulo2.Id, "parcelamento",
            new DateTime(2025, 2, 20), new DateTime(2025, 1, 21),
            parcelas: 2);
        var doContrato2 = (await FaturasAsync(vendedor.Cliente))
            .Where(f => f.ContratoId == contrato2.Id).ToList();
        doContrato2.Should().HaveCount(3);
        var original2 = doContrato2.Single(
            f => f.TituloId == titulo2.Id);
        original2.Status.Should().Be("renegociada");
        original2.QuantidadeSubstitutas.Should().Be(2);
        doContrato2.Where(f => f.Id != original2.Id)
            .Should().OnlyContain(
                f => f.FaturaOrigemId == original2.Id);
    }

    // Título anterior à Fase 3: nenhuma fatura nasce em
    // massa; o vendedor emite sob demanda, uma a uma.
    // Outro vendedor não vê nem emite; o dono, mesmo
    // com a flag desligada, lista e emite normalmente.
    [Fact]
    public async Task TituloAntigo_SobDemanda_IsolamentoEFlagDesligadaNaoBloqueia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var antigo = SemearTituloAntigo(
            conn, contrato.Id, numero: 2,
            periodoInicio: new DateTime(2025, 2, 1),
            vencimento: new DateTime(2025, 2, 10));

        // Sem retroativo em massa: só a fatura de janeiro.
        (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle();
        (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Single(t => t.Id == antigo).FaturaNumero
            .Should().BeNull();

        // Outro vendedor: não emite, não lista, não detalha.
        (await EmitirAsync(outro.Cliente, antigo))
            .Should().BeOfType<EmitirFaturaResult.NaoEncontrada>();
        (await FaturasAsync(outro.Cliente)).Should().BeEmpty();

        var emitida = (await EmitirAsync(vendedor.Cliente, antigo))
            .Should().BeOfType<EmitirFaturaResult.Sucesso>()
            .Subject.Fatura;
        emitida.Sequencia.Should().Be(2);
        (await BuscarFaturaAsync(outro.Cliente, emitida.Id))
            .Should().BeOfType<BuscarFaturaResult.NaoEncontrada>();

        // Flag desligada depois: lista e emissão continuam
        // normais (sem controle de flag), sem duplicar.
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var lista = await new ListarFaturasHandler(Repo())
            .HandleAsync(vendedor.Cliente, null, null, null, 1, 50);
        lista.Should().BeOfType<ListarFaturasResult.Sucesso>()
            .Which.Pagina.Itens.Should().HaveCount(2);
        (await EmitirAsync(vendedor.Cliente, antigo))
            .Should().BeOfType<EmitirFaturaResult.Sucesso>()
            .Which.Fatura.Id.Should().Be(emitida.Id);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM fatura WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(2);
    }

    // Sequência sob concorrência e rollback: duas
    // emissões simultâneas do mesmo vendedor recebem
    // números distintos e contínuos; emissão desfeita
    // por rollback não consome número nem duplica.
    [Fact]
    public async Task Sequencia_ConcorrenciaERollbackSemDuplicar()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato1 = await CriarContratoMensalAsync(conn, vendedor);
        var contrato2 = await CriarContratoMensalAsync(conn, vendedor);
        var antigo1 = SemearTituloAntigo(
            conn, contrato1.Id, numero: 2,
            periodoInicio: new DateTime(2025, 2, 1),
            vencimento: new DateTime(2025, 2, 10));
        var antigo2 = SemearTituloAntigo(
            conn, contrato2.Id, numero: 2,
            periodoInicio: new DateTime(2025, 2, 1),
            vencimento: new DateTime(2025, 2, 10));

        var resultados = await Task.WhenAll(
            EmitirAsync(vendedor.Cliente, antigo1),
            EmitirAsync(vendedor.Cliente, antigo2));
        var sequencias = resultados
            .Select(r => r.Should()
                .BeOfType<EmitirFaturaResult.Sucesso>()
                .Subject.Fatura.Sequencia)
            .OrderBy(s => s).ToList();
        sequencias.Should().Equal(3, 4);

        // Rollback devolve o número: a emissão seguinte
        // usa a sequência 5, sem buraco nem duplicata.
        var antigo3 = SemearTituloAntigo(
            conn, contrato1.Id, numero: 3,
            periodoInicio: new DateTime(2025, 3, 1),
            vencimento: new DateTime(2025, 3, 10));
        var factory = new DbConnectionFactory(_connectionString);
        using (var uow = new UnitOfWork(factory))
        {
            await uow.BeginAsync();
            var desfeita = await new ContratoRepository(factory)
                .EmitirFaturaAsync(
                    uow.Connection, uow.Transaction, antigo3,
                    null, "sob_demanda");
            desfeita.Should().NotBeNull();
            desfeita!.Sequencia.Should().Be(5);
            await uow.RollbackAsync();
        }
        var emitida = (await EmitirAsync(vendedor.Cliente, antigo3))
            .Should().BeOfType<EmitirFaturaResult.Sucesso>()
            .Subject.Fatura;
        emitida.Sequencia.Should().Be(5);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM (
                  SELECT sequencia FROM fatura
                  WHERE id_cliente = @Id
                  GROUP BY sequencia HAVING COUNT(*) > 1) dup",
            new { Id = vendedor.Cliente }).Should().Be(0);
    }

    // Status derivado acompanha o título: baixa parcial
    // mantém vencida com saldo menor, quitação vira paga
    // e contrato cancelado marca a fatura cancelada —
    // sempre consultável, nunca editada.
    [Fact]
    public async Task StatusDerivado_ParcialPagaCancelada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);

        var parcial = await CriarContratoMensalAsync(conn, vendedor);
        var tituloParcial = (await TitulosAsync(
                vendedor.Cliente, parcial.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, tituloParcial.Id, 10_000,
            new DateTime(2025, 1, 1));
        var faturaParcial = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == parcial.Id);
        faturaParcial.Status.Should().Be("vencida");
        faturaParcial.SaldoCentavos.Should().Be(17_000);
        faturaParcial.ValorCentavos.Should().Be(27_000);

        var quitado = await CriarContratoMensalAsync(conn, vendedor);
        var tituloQuitado = (await TitulosAsync(
                vendedor.Cliente, quitado.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, tituloQuitado.Id, 27_000,
            new DateTime(2025, 1, 1));
        (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == quitado.Id).Status
            .Should().Be("paga");

        var cancelado = await CriarContratoMensalAsync(conn, vendedor);
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' WHERE id = @Id",
            new { Id = cancelado.Id });
        (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == cancelado.Id).Status
            .Should().Be("cancelada");
    }

    // Compra única parcelada: cada parcela nasce com a
    // fatura dela, competência no mês do vencimento e
    // sequência contínua. Vendedor pessoa física usa o
    // CPF cadastrado no número (A7).
    [Fact]
    public async Task CompraUnicaParcelas_E_VendedorCpf()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678909",
            tipoInscricao: 1);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, SemearLicenca(conn, vendedor),
            tipo: "compra_unica", periodicidade: null,
            inicio: new DateTime(2025, 1, 10), diaVencimento: 10,
            numeroParcelas: 3));

        var faturas = (await FaturasAsync(vendedor.Cliente))
            .Where(f => f.ContratoId == contrato.Id)
            .OrderBy(f => f.Sequencia).ToList();
        faturas.Select(f => f.Numero).Should().Equal(
            "01/2025/12345678909/00001",
            "02/2025/12345678909/00002",
            "03/2025/12345678909/00003");
        faturas.Should().OnlyContain(f => f.ValorCentavos == 9_000);
    }

    // V023: tabela, unicidades, imutabilidade e trilha —
    // sem coluna de Pix nem token de link (Fase 4 e
    // F4). A referência fiscal entrou na V025 (tarefa
    // 3.6), como único campo editável da fatura.
    [Fact]
    public void V023_TabelaUnicidadesImutabilidadeESemPixNemLink()
    {
        using var conn = Abrir();
        var colunas = conn.Query<string>(
            @"SELECT column_name FROM information_schema.columns
              WHERE table_name = 'fatura'").ToList();
        colunas.Should().Contain(
            ["numero", "sequencia", "fatura_origem_id",
             "emissor_documento", "multa_percentual"]);
        colunas.Should().NotContain(c =>
            c.Contains("pix", StringComparison.Ordinal)
            || c.Contains("token", StringComparison.Ordinal));
        colunas.Should().Contain(
            ["referencia_fiscal_tipo",
             "referencia_fiscal_numero"]);

        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contratoId = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO contrato
                  (id, id_cliente, cliente_nome, tipo,
                   periodicidade, valor_periodo_centavos,
                   quantidade_contratada)
              VALUES (@Id, @Cliente, 'Cliente Final Teste',
                      'assinatura', 'mensal', 27000, 3)",
            new { Id = contratoId, Cliente = vendedor.Cliente });
        var titulo = SemearTituloAntigo(
            conn, contratoId, numero: 1,
            periodoInicio: new DateTime(2025, 1, 1),
            vencimento: new DateTime(2025, 1, 10));
        SemearFatura(
            conn, vendedor.Cliente, contratoId, titulo,
            sequencia: 1, numero: "01/2025/doc/00001");

        // Uma fatura por título e sequência única por
        // vendedor são garantia do banco.
        var duplicarTitulo = () => SemearFatura(
            conn, vendedor.Cliente, contratoId, titulo,
            sequencia: 2, numero: "01/2025/doc/00002");
        duplicarTitulo.Should().Throw<PostgresException>();
        var titulo2 = SemearTituloAntigo(
            conn, contratoId, numero: 2,
            periodoInicio: new DateTime(2025, 2, 1),
            vencimento: new DateTime(2025, 2, 10));
        var duplicarSequencia = () => SemearFatura(
            conn, vendedor.Cliente, contratoId, titulo2,
            sequencia: 1, numero: "02/2025/doc/00001");
        duplicarSequencia.Should().Throw<PostgresException>();

        // Fotografia imutável: nem UPDATE nem DELETE.
        var editar = () => conn.Execute(
            "UPDATE fatura SET valor_centavos = 1 WHERE titulo_id = @Id",
            new { Id = titulo });
        editar.Should().Throw<PostgresException>();
        var apagar = () => conn.Execute(
            "DELETE FROM fatura WHERE titulo_id = @Id",
            new { Id = titulo });
        apagar.Should().Throw<PostgresException>();
    }

    private ContratoRepository Repo() =>
        new(new DbConnectionFactory(_connectionString));

    private async Task<IReadOnlyList<FaturaResult>> FaturasAsync(
        Guid vendedor)
    {
        var resultado = await new ListarFaturasHandler(Repo())
            .HandleAsync(vendedor, null, null, null, 1, 100);
        return resultado.Should()
            .BeOfType<ListarFaturasResult.Sucesso>()
            .Subject.Pagina.Itens;
    }

    private async Task<BuscarFaturaResult> BuscarFaturaAsync(
        Guid vendedor, Guid faturaId) =>
        await new BuscarFaturaHandler(Repo())
            .HandleAsync(vendedor, faturaId);

    private async Task<EmitirFaturaResult> EmitirAsync(
        Guid vendedor, Guid tituloId)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new EmitirFaturaTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(vendedor, null, tituloId);
    }

    private async Task<GeracaoAutomaticaTitulosResultado>
        RodarJobAsync(DateTime dataReferencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new GeracaoAutomaticaTitulosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<GeracaoAutomaticaTitulosService>.Instance);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var resultado = await new ListarTitulosContratoHandler(Repo())
            .HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>()
            .Subject.Titulos;
    }

    private async Task<GerarProximoTituloResult> GerarProximoAsync(
        Guid vendedor, Guid contratoId, DateTime vencimento)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new GerarProximoTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new GerarProximoTituloCommand(
                vendedor, null, contratoId, vencimento));
    }

    private async Task<RenegociarTituloResult> RenegociarAsync(
        Guid vendedor, Guid tituloId, string forma,
        DateTime vencimento, DateTime referencia,
        int? parcelas = null)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RenegociarTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new RenegociarTituloCommand(
                vendedor, null, tituloId, forma, vencimento,
                parcelas, 0, null),
            referencia);
    }

    private async Task BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos,
        DateTime dataBaixa)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new RegistrarBaixaCommand(
                vendedor, null, tituloId, dataBaixa,
                valorCentavos, "pix_manual", null));
        resultado.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>();
    }

    private async Task<ContratoDetalheResult>
        CriarContratoMensalAsync(
            NpgsqlConnection conn, VendedorSemeado vendedor) =>
        await CriarContratoAsync(Comando(
            vendedor.Cliente, SemearLicenca(conn, vendedor)));

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        CriarContratoCommand comando)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(comando);
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
    }

    private static CriarContratoCommand Comando(
        Guid vendedor, Guid licenca,
        string tipo = "assinatura",
        string? periodicidade = "mensal",
        DateTime? inicio = null,
        int diaVencimento = 10,
        int? numeroParcelas = null,
        bool gerarPrimeiroTituloAutomatico = true) => new(
        IdCliente: vendedor,
        IdUsuario: null,
        LicencaId: licenca,
        Tipo: tipo,
        Periodicidade: periodicidade,
        DataInicio: inicio ?? new DateTime(2025, 1, 1),
        DiaVencimento: diaVencimento,
        PeriodoTesteDias: 7,
        TipoContagem: "usuario",
        QuantidadeContratada: 3,
        PrecoUnitarioCentavos: 9_000,
        DescontoPercentual: 0,
        NumeroParcelas: numeroParcelas,
        ReferenciaFiscal: null,
        GerarPrimeiroTituloAutomatico: gerarPrimeiroTituloAutomatico,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: "proximo_titulo",
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        Regua: null);

    // Título como os anteriores à Fase 3: gravado direto,
    // sem fatura — é ele que ganha a fatura sob demanda.
    private static Guid SemearTituloAntigo(
        NpgsqlConnection conn, Guid contratoId, int numero,
        DateTime? periodoInicio, DateTime vencimento,
        string tipo = "periodo")
    {
        var titulo = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo, valor_centavos,
                   vencimento, status, periodo_inicio, periodo_fim,
                   quantidade_fotografada, preco_unitario_centavos,
                   meses_fotografados, desconto_percentual)
              VALUES (@Id, @Contrato, @Numero, @Tipo, 27000,
                      @Vencimento, 'aberto', @PeriodoInicio,
                      @PeriodoFim, 3, 9000, 1, 0)",
            new
            {
                Id = titulo, Contrato = contratoId,
                Numero = numero, Tipo = tipo,
                Vencimento = vencimento.Date,
                PeriodoInicio = periodoInicio?.Date,
                PeriodoFim = periodoInicio?.Date
                    .AddMonths(1).AddDays(-1),
            });
        return titulo;
    }

    private static void SemearFatura(
        NpgsqlConnection conn, Guid vendedor, Guid contratoId,
        Guid tituloId, long sequencia, string numero)
    {
        conn.Execute(
            @"INSERT INTO fatura
                  (id_cliente, contrato_id, titulo_id, sequencia,
                   numero, competencia_mes, competencia_ano,
                   emissor_nome, emissor_documento,
                   cliente_final_nome, item_descricao,
                   titulo_numero, titulo_tipo, quantidade,
                   preco_unitario_centavos, meses,
                   desconto_percentual, valor_centavos,
                   vencimento, multa_percentual,
                   juros_mensal_percentual)
              VALUES (@Cliente, @Contrato, @Titulo, @Sequencia,
                      @Numero, 1, 2027, 'Vendedor Teste', 'doc',
                      'Cliente Final Teste', 'Aplicação Teste',
                      1, 'periodo', 3, 9000, 1, 0, 27000,
                      '2027-01-10', 2, 1)",
            new
            {
                Cliente = vendedor, Contrato = contratoId,
                Titulo = tituloId, Sequencia = sequencia,
                Numero = numero,
            });
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo,
        string? documento = null, int tipoInscricao = 2)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', @Tipo, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Tipo = tipoInscricao,
                Doc = documento ?? sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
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
}
