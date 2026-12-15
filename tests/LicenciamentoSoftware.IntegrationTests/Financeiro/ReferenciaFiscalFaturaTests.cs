using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using LicenciamentoSoftware.Infrastructure.Pdf;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Referência do documento fiscal do vendedor na
/// fatura com PostgreSQL real (Fase 3, tarefa 3.6,
/// issue #295). Cobre T3.6.1 da spec:
///
///   referência (tipo + número/chave) salva e exibida
///   na lista/detalhe e no PDF, junto do aviso fixo
///   "Documento de cobrança — não é nota fiscal"; sem
///   referência, campo vazio e nada inventado;
///   editável e limpável com trilha de quem/quando e
///   antes/depois; é o único campo que muda depois da
///   emissão — a fotografia continua imutável também
///   no banco (trigger da V025); validação de tamanho
///   e de tipo+número juntos; isolamento entre
///   vendedores e flag desligada sem vazar dado.
///
/// Exemplo datado: mensal de 3 x R$ 90,00 = R$ 270,00,
/// início e vencimento do primeiro título em
/// 01/01/2025, fatura 01/2025/12345678000190/00001;
/// o vendedor emite a NFS-e 000123 no sistema dele e
/// registra a referência aqui — a emissão fiscal não
/// é da plataforma.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection.
/// </summary>
[Trait("Category", "Integration")]
public class ReferenciaFiscalFaturaTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ReferenciaFiscalFaturaTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_referencia_fiscal_{Guid.NewGuid():N}";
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

    // T3.6.1 — sem referência, campo vazio na tela e
    // no PDF (só o aviso fixo de que não é nota
    // fiscal); registrada, aparece na lista, no
    // detalhe e no PDF; corrigir e limpar gravam
    // trilha com quem/quando; salvar o mesmo valor de
    // novo é no-op sem trilha nova. A fotografia
    // (número, valor, vencimento) não muda em nenhum
    // passo.
    [Fact]
    public async Task T361_SalvaExibeEditaELimpaComTrilha()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var usuario = SemearUsuario(conn, vendedor.Cliente);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        fatura.Numero.Should().Be("01/2025/12345678000190/00001");
        fatura.ValorCentavos.Should().Be(27_000);
        fatura.ReferenciaFiscalTipo.Should().BeNull();
        fatura.ReferenciaFiscalNumero.Should().BeNull();
        fatura.ReferenciaFiscalAtualizadaEm.Should().BeNull();

        var linhasSem = LinhasDe(fatura);
        linhasSem.Should().Contain(
            "Documento de cobrança — não é nota fiscal.");
        linhasSem.Should().NotContain(l =>
            l.Contains(
                "Referência fiscal do emissor",
                StringComparison.Ordinal));

        // Registra com espaços nas bordas: salva limpo.
        var registrada = (await RegistrarAsync(
                vendedor.Cliente, usuario, fatura.Id,
                " NFS-e ", " 000123 "))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Sucesso>()
            .Subject.Fatura;
        registrada.ReferenciaFiscalTipo.Should().Be("NFS-e");
        registrada.ReferenciaFiscalNumero.Should().Be("000123");
        registrada.ReferenciaFiscalAtualizadaEm.Should()
            .NotBeNull();
        registrada.Numero.Should().Be(fatura.Numero);
        registrada.ValorCentavos.Should().Be(27_000);
        registrada.Vencimento.Should().Be(fatura.Vencimento);

        // Exibida na lista e no detalhe (a tela lê os
        // dois) e no PDF gerado na hora.
        (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject
            .ReferenciaFiscalNumero.Should().Be("000123");
        var detalhe = (await new BuscarFaturaHandler(Repo())
                .HandleAsync(vendedor.Cliente, fatura.Id))
            .Should().BeOfType<BuscarFaturaResult.Sucesso>()
            .Subject.Fatura;
        detalhe.ReferenciaFiscalTipo.Should().Be("NFS-e");
        LinhasDe(detalhe).Should().Contain(
            "Referência fiscal do emissor: NFS-e 000123 " +
            "(documento emitido no sistema do emissor).");
        LinhasDe(detalhe).Should().Contain(
            "Documento de cobrança — não é nota fiscal.");

        EventosTrilha(conn, contrato.Id,
            "fatura_referencia_fiscal").Should().Be(1);
        conn.QuerySingle<Guid?>(
            @"SELECT ator_usuario_id FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_referencia_fiscal'",
            new { Id = contrato.Id }).Should().Be(usuario);
        conn.QuerySingle<string>(
            @"SELECT dados_depois->>'ReferenciaFiscalNumero'
              FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_referencia_fiscal'",
            new { Id = contrato.Id }).Should().Be("000123");

        // Mesmo valor de novo: no-op, sem trilha nova.
        (await RegistrarAsync(
                vendedor.Cliente, usuario, fatura.Id,
                "NFS-e", "000123"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Sucesso>();
        EventosTrilha(conn, contrato.Id,
            "fatura_referencia_fiscal").Should().Be(1);

        // Corrige para NF-e com a chave de 44 dígitos:
        // trilha guarda o antes/depois.
        const string chave =
            "35250112345678000190550010000001231000001234";
        var corrigida = (await RegistrarAsync(
                vendedor.Cliente, usuario, fatura.Id,
                "NF-e", chave))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Sucesso>()
            .Subject.Fatura;
        corrigida.ReferenciaFiscalTipo.Should().Be("NF-e");
        corrigida.ReferenciaFiscalNumero.Should().Be(chave);
        LinhasDe(corrigida).Should().Contain(
            $"Referência fiscal do emissor: NF-e {chave} " +
            "(documento emitido no sistema do emissor).");
        EventosTrilha(conn, contrato.Id,
            "fatura_referencia_fiscal").Should().Be(2);
        conn.QuerySingle<string>(
            @"SELECT dados_depois
                   ->>'ReferenciaFiscalNumeroAnterior'
              FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_referencia_fiscal'
                AND dados_depois->>'ReferenciaFiscalNumero'
                    = @Chave",
            new { Id = contrato.Id, Chave = chave })
            .Should().Be("000123");

        // Limpa (os dois vazios): campo volta a vazio,
        // PDF sem a linha e trilha da remoção.
        var limpa = (await RegistrarAsync(
                vendedor.Cliente, usuario, fatura.Id, null, null))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Sucesso>()
            .Subject.Fatura;
        limpa.ReferenciaFiscalTipo.Should().BeNull();
        limpa.ReferenciaFiscalNumero.Should().BeNull();
        LinhasDe(limpa).Should().NotContain(l =>
            l.Contains(
                "Referência fiscal do emissor",
                StringComparison.Ordinal));
        EventosTrilha(conn, contrato.Id,
            "fatura_referencia_fiscal").Should().Be(3);
        conn.QuerySingle<string>(
            @"SELECT descricao FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_referencia_fiscal'
                AND dados_depois->>'ReferenciaFiscalNumero'
                    IS NULL",
            new { Id = contrato.Id })
            .Should().Contain("removida");
    }

    // T3.6.1 (validação e isolamento) — tipo sem
    // número (e o contrário), texto longo demais e
    // quebra de linha são recusados sem gravar nada;
    // fatura de outro vendedor e flag desligada
    // respondem não encontrada, sem vazar dado.
    [Fact]
    public async Task T361_ValidacaoIsolamentoEFlagDesligada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;

        (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id, "NFS-e", null))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Invalido>();
        (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id, " ", "000123"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Invalido>();
        (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id,
                new string('N', 31), "000123"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Invalido>();
        (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id,
                "NFS-e", new string('1', 101)))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Invalido>();
        (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id,
                "NFS-e", "000\n123"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Invalido>();

        var intacta = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        intacta.ReferenciaFiscalTipo.Should().BeNull();
        EventosTrilha(conn, contrato.Id,
            "fatura_referencia_fiscal").Should().Be(0);

        // Outro vendedor não registra na fatura alheia.
        var outro = SemearVendedor(conn, moduloAtivo: true);
        (await RegistrarAsync(
                outro.Cliente, null, fatura.Id, "NFS-e", "999"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.NaoEncontrada>();
        (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject
            .ReferenciaFiscalNumero.Should().BeNull();

        // Flag desligada depois de criar: some sem
        // vazar (cria com a flag ligada, desliga depois,
        // padrão das fases anteriores).
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = vendedor.Cliente });
        (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id,
                "NFS-e", "000123"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.NaoEncontrada>();
        EventosTrilha(conn, contrato.Id,
            "fatura_referencia_fiscal").Should().Be(0);
    }

    // T3.6.1 (imutabilidade) — no banco, só a
    // referência muda: UPDATE na fotografia (sozinho
    // ou junto com a referência) e DELETE continuam
    // recusados pelo trigger, como na V023.
    [Fact]
    public async Task T361_FotografiaImutavelNoBanco()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;

        var mexerValor = () => conn.Execute(
            @"UPDATE fatura SET valor_centavos = 1
              WHERE id = @Id",
            new { Id = fatura.Id });
        mexerValor.Should().Throw<PostgresException>();

        var mexerJunto = () => conn.Execute(
            @"UPDATE fatura
              SET referencia_fiscal_tipo = 'NFS-e',
                  referencia_fiscal_numero = '000123',
                  numero = 'adulterado'
              WHERE id = @Id",
            new { Id = fatura.Id });
        mexerJunto.Should().Throw<PostgresException>();

        var excluir = () => conn.Execute(
            "DELETE FROM fatura WHERE id = @Id",
            new { Id = fatura.Id });
        excluir.Should().Throw<PostgresException>();

        // Pelo caminho de produção, a referência muda
        // e a fotografia fica.
        var registrada = (await RegistrarAsync(
                vendedor.Cliente, null, fatura.Id,
                "Recibo", "R-42"))
            .Should().BeOfType<
                RegistrarReferenciaFiscalResult.Sucesso>()
            .Subject.Fatura;
        registrada.ReferenciaFiscalTipo.Should().Be("Recibo");
        registrada.Numero.Should().Be(fatura.Numero);
        registrada.ValorCentavos.Should().Be(27_000);
    }

    private static List<string> LinhasDe(FaturaResult fatura) =>
        new PdfSharpFaturaPdfGerador()
            .Gerar(fatura, new DateTime(2025, 1, 20))
            .Linhas.Select(l => l.Texto).ToList();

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

    private async Task<RegistrarReferenciaFiscalResult>
        RegistrarAsync(
            Guid vendedor, Guid? usuario, Guid faturaId,
            string? tipo, string? numero)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarReferenciaFiscalFaturaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, usuario, faturaId, tipo, numero);
    }

    private async Task<ContratoDetalheResult>
        CriarContratoMensalAsync(
            NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new CriarContratoCommand(
                IdCliente: vendedor.Cliente,
                IdUsuario: null,
                LicencaId: SemearLicenca(conn, vendedor),
                Tipo: "assinatura",
                Periodicidade: "mensal",
                DataInicio: new DateTime(2025, 1, 1),
                DiaVencimento: 10,
                PeriodoTesteDias: 7,
                TipoContagem: "usuario",
                QuantidadeContratada: 3,
                PrecoUnitarioCentavos: 9_000,
                DescontoPercentual: 0,
                NumeroParcelas: null,
                ReferenciaFiscal: null,
                GerarPrimeiroTituloAutomatico: true,
                PoliticaPosQuitacao: "fim_vigencia_anterior",
                RegraAmpliacao: "proximo_titulo",
                RegraTransferencia: "transferencia_gratuita",
                PoliticaDevolucao: "proporcional",
                Regua: null));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
    }

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo",
            new { Id = contratoId, Tipo = tipo });

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo,
        string? documento = null)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 2, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente,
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

    private static Guid SemearUsuario(
        NpgsqlConnection conn, Guid cliente)
    {
        var usuario = Guid.NewGuid();
        var sufixo = usuario.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO usuario (id, id_cliente, nome, senha_hash, email)
              VALUES (@Id, @Cliente, 'Operador Teste', 'hash-teste', @Email)",
            new
            {
                Id = usuario, Cliente = cliente,
                Email = $"operador{sufixo}@teste.local",
            });
        return usuario;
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
