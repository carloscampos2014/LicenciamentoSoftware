using System.Data;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Persistence;

/// <summary>
/// Fase 0 do módulo financeiro (tarefas 0.6/0.7) — migration V012 e
/// a coluna modulo_financeiro_ativo (hoje sem uso: financeiro
/// sempre disponível, a coluna e o default continuam).
/// Testes da spec:
///   T0.7.1 snapshot das licenças antes/depois da V012 idêntico;
///   T0.7.2 conta com a flag desligada: validação considera a régua;
///   T0.7.3 suspensão aplicada vale igual com a flag ligada ou não;
///   T0.6.3 baixa parcial + complementar fecha o título e baixa além
///          do valor é rejeitada.
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão de MigrationTests).
/// </summary>
[Trait("Category", "Integration")]
public class ModuloFinanceiroMigrationTests : IDisposable
{
    private static readonly Guid TipoPermanente = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TipoPeriodo    = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ModuloFinanceiroMigrationTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_financeiro_{Guid.NewGuid():N}";
        _connectionString = ReplaceDatabase(baseConn, _testDatabase);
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

    // ------------------------------------------------------------------
    // T0.7.1 — V012 não altera vigência, quantidade ou status de
    // nenhuma licença existente, e nenhuma ganha contrato retroativo.
    // Aplica V001..V011, semeia licenças, tira snapshot, aplica a V012
    // e compara licença por licença (diferença exigida: zero).
    // ------------------------------------------------------------------
    [Fact]
    public void T071_V012_NaoAlteraLicencasExistentes()
    {
        CriarBanco();
        AplicarScripts(excluirV012: true);

        using var conn = Abrir();
        var vendedor = SemearVendedorComLicenca(conn, TipoPeriodo, moduloFinanceiroAtivo: null);
        conn.Execute(
            @"INSERT INTO licenca_periodo (licenca_id, data_inicio, data_fim, renovacao_automatica)
              VALUES (@Licenca, '2026-01-01', '2027-01-01', TRUE)",
            new { vendedor.Licenca });

        var antes = SnapshotLicencas(conn);

        AplicarScripts(somenteV012: true);

        var depois = SnapshotLicencas(conn);
        depois.Should().BeEquivalentTo(antes);

        // Vendedor existente mantém a flag desligada mesmo com a
        // V018 (correção de 13/12/2026 vale só para conta nova)
        // e nenhum contrato retroativo é criado.
        conn.QuerySingle<bool>(
            "SELECT modulo_financeiro_ativo FROM cliente WHERE id = @Id",
            new { Id = vendedor.Cliente }).Should().BeFalse();
        conn.QuerySingle<int>("SELECT COUNT(*) FROM contrato").Should().Be(0);

        // As cinco tabelas da 0.6 existem e os padrões globais da régua
        // (decisão 0.1) foram semeados como dados.
        var tabelas = conn.Query<string>(
            @"SELECT table_name FROM information_schema.tables
              WHERE table_schema = 'public' AND table_type = 'BASE TABLE'").ToList();
        tabelas.Should().Contain(
            ["contrato", "titulo", "baixa", "evento_trilha", "configuracao_regua"]);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM configuracao_regua
              WHERE contrato_id IS NULL AND id_cliente IS NULL").Should().Be(5);
    }

    // ------------------------------------------------------------------
    // Correção do Carlos (13/12/2026, tarefa 2.6): conta nova nasce
    // com modulo_financeiro_ativo ligado pelo DEFAULT e conta
    // existente mantém o valor gravado. A coluna e o default
    // continuam no banco, mas a flag não controla mais nada.
    // ------------------------------------------------------------------
    [Fact]
    public void ContaNova_NasceComModuloFinanceiroLigado_ExistenteMantemEstado()
    {
        new DatabaseMigrator(_connectionString).MigrateUp();
        using var conn = Abrir();

        // Existente com flag desligada continua desligada.
        var existente = SemearVendedorComLicenca(
            conn, TipoPermanente, moduloFinanceiroAtivo: false);
        conn.QuerySingle<bool>(
            "SELECT modulo_financeiro_ativo FROM cliente WHERE id = @Id",
            new { Id = existente.Cliente }).Should().BeFalse();

        // Conta nova: INSERT sem a flag (como o cadastro público,
        // via ClienteRepository) nasce ligada pelo DEFAULT da V018.
        var nova = Guid.NewGuid();
        var sufixo = nova.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, 'Conta Nova', 1, @Doc, @Email)",
            new { Id = nova, Doc = sufixo, Email = $"nova{sufixo}@teste.local" });
        conn.QuerySingle<bool>(
            "SELECT modulo_financeiro_ativo FROM cliente WHERE id = @Id",
            new { Id = nova }).Should().BeTrue();
    }

    // ------------------------------------------------------------------
    // T0.7.2 (invertido) — Conta com modulo_financeiro_ativo=false:
    // a validação considera a régua como qualquer conta. Título
    // vencido em 12/10/2026 (60 dias antes do relógio fixo de
    // 11/12/2026) com a suspensão aplicada pelo job (estágio 4
    // gravado, H2) devolve LicencaSuspensa.
    // ------------------------------------------------------------------
    [Fact]
    public async Task T072_ContaComFlagDesligada_ValidacaoConsideraReguaESuspensao()
    {
        new DatabaseMigrator(_connectionString).MigrateUp();
        using var conn = Abrir();
        var vendedor = SemearVendedorComLicenca(conn, TipoPermanente, moduloFinanceiroAtivo: false);
        SemearContratoComTituloVencido(conn, vendedor);
        conn.Execute(
            @"UPDATE titulo SET vencimento = DATE '2026-10-12'
              WHERE contrato_id IN
                  (SELECT id FROM contrato WHERE id_cliente = @Id)",
            new { Id = vendedor.Cliente });
        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem)
              SELECT id, 4, 'Aplicação automática (teste)',
                     'automatica'
              FROM contrato WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente });

        var resultado = await CriarHandlerLogin().HandleAsync(
            new ValidarLoginCommand(vendedor.Licenca, "usuario@empresa.com"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarLoginResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
    }

    // ------------------------------------------------------------------
    // T0.7.3 (invertido) — A flag não manda: com a suspensão
    // aplicada (estágio 4 gravado), A suspende com a flag
    // ligada e continua suspenso depois de desligá-la, sem
    // apagar os dados. B, com a flag desligada e o mesmo
    // título vencido mas sem aplicação gravada, valida com
    // o estágio da régua na resposta (teto tolerância, H2).
    // ------------------------------------------------------------------
    [Fact]
    public async Task T073_SuspensaoAplicada_NaoDependeDaFlag()
    {
        new DatabaseMigrator(_connectionString).MigrateUp();
        using var conn = Abrir();
        var vendedorA = SemearVendedorComLicenca(conn, TipoPermanente, moduloFinanceiroAtivo: true);
        var vendedorB = SemearVendedorComLicenca(conn, TipoPermanente, moduloFinanceiroAtivo: false);
        SemearContratoComTituloVencido(conn, vendedorA);
        SemearContratoComTituloVencido(conn, vendedorB);
        // Vencimento determinístico: 60 dias antes do
        // relógio fixo (11/12/2026), calculado estágio 4.
        conn.Execute(
            @"UPDATE titulo SET vencimento = DATE '2026-10-12'
              WHERE contrato_id IN
                  (SELECT id FROM contrato
                   WHERE id_cliente IN (@A, @B))",
            new { A = vendedorA.Cliente, B = vendedorB.Cliente });
        // Suspensão aplicada pelo job da tarefa 5.4 (H2):
        // desde a H2, calculado sem aplicação gravada não
        // suspende a validação.
        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem)
              SELECT id, 4, 'Aplicação automática (teste)',
                     'automatica'
              FROM contrato WHERE id_cliente = @Id",
            new { Id = vendedorA.Cliente });

        var handler = CriarHandlerLogin();

        (await handler.HandleAsync(new ValidarLoginCommand(vendedorA.Licenca, "a@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>();
        var sucessoB = (await handler.HandleAsync(
                new ValidarLoginCommand(vendedorB.Licenca, "b@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.Sucesso>().Subject;
        sucessoB.Financeiro.Should().NotBeNull();
        sucessoB.Financeiro!.Estagio.Should().Be(2);
        sucessoB.Financeiro.EstagioCalculado.Should().Be(4);

        // Desligar a flag não muda nada e preserva os dados.
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = FALSE WHERE id = @Id",
            new { Id = vendedorA.Cliente });

        (await handler.HandleAsync(new ValidarLoginCommand(vendedorA.Licenca, "a@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>();
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM titulo t JOIN contrato c ON c.id = t.contrato_id WHERE c.id_cliente = @Id",
            new { Id = vendedorA.Cliente }).Should().Be(1);
    }

    // ------------------------------------------------------------------
    // T0.6.3 — Baixa parcial seguida de complementar fecha o título;
    // baixa além do valor é rejeitada pelo banco. Baixa é imutável.
    // ------------------------------------------------------------------
    [Fact]
    public void T063_BaixaParcialEComplementar_FechaTitulo_EExcedenteERejeitado()
    {
        new DatabaseMigrator(_connectionString).MigrateUp();
        using var conn = Abrir();
        var vendedor = SemearVendedorComLicenca(conn, TipoPermanente, moduloFinanceiroAtivo: false);
        var titulo = SemearContratoComTituloVencido(conn, vendedor, valorCentavos: 10_000);

        InserirBaixa(conn, titulo, 4_000);
        StatusTitulo(conn, titulo).Should().Be("aberto");

        InserirBaixa(conn, titulo, 6_000);
        StatusTitulo(conn, titulo).Should().Be("baixado");

        // Excedente: rejeitado pela restrição de saldo da V012.
        var excedente = () => InserirBaixa(conn, titulo, 1);
        excedente.Should().Throw<PostgresException>();

        // Imutabilidade: baixa não pode ser editada nem excluída.
        var editar = () => conn.Execute(
            "UPDATE baixa SET valor_centavos = 1 WHERE titulo_id = @Titulo",
            new { Titulo = titulo });
        editar.Should().Throw<PostgresException>();
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed record VendedorSemeado(Guid Cliente, Guid Licenca);

    private ValidarLoginHandler CriarHandlerLogin() => new(
        new ValidacaoLicencaRepository(new DbConnectionFactory(_connectionString)),
        new SessaoRepoNaoUsado(),
        new LogRepoNaoUsado(),
        new UnitOfWorkNaoUsado(),
        new ClockFixo(),
        NullLogger<ValidarLoginHandler>.Instance);

    private NpgsqlConnection Abrir()
    {
        var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private void CriarBanco()
    {
        var adminConn = ReplaceDatabase(_connectionString, "postgres");
        using var conn = new NpgsqlConnection(adminConn);
        conn.Open();
        conn.Execute($"CREATE DATABASE \"{_testDatabase}\"");
    }

    /// <summary>
    /// Aplica os scripts SQL embarcados na ordem, sem o journal do DbUp,
    /// para conseguir parar antes da V012 (snapshot "antes") e depois
    /// aplicar só ela. Os scripts são idempotentes no padrão do projeto.
    /// </summary>
    private void AplicarScripts(bool excluirV012 = false, bool somenteV012 = false)
    {
        var assembly = typeof(DatabaseMigrator).Assembly;
        var scripts = assembly.GetManifestResourceNames()
            .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Where(n => somenteV012
                ? n.Contains("V012", StringComparison.Ordinal)
                    || n.Contains("V013", StringComparison.Ordinal)
                    || n.Contains("V014", StringComparison.Ordinal)
                    || n.Contains("V015", StringComparison.Ordinal)
                    || n.Contains("V016", StringComparison.Ordinal)
                    || n.Contains("V017", StringComparison.Ordinal)
                : !excluirV012
                    || (!n.Contains("V012", StringComparison.Ordinal)
                        && !n.Contains("V013", StringComparison.Ordinal)
                        && !n.Contains("V014", StringComparison.Ordinal)
                        && !n.Contains("V015", StringComparison.Ordinal)
                        && !n.Contains("V016", StringComparison.Ordinal)
                        && !n.Contains("V017", StringComparison.Ordinal)
                        && !n.Contains("V018", StringComparison.Ordinal)
                        && !n.Contains("V019", StringComparison.Ordinal)
                        && !n.Contains("V020", StringComparison.Ordinal)
                        && !n.Contains("V021", StringComparison.Ordinal)
                        && !n.Contains("V022", StringComparison.Ordinal)
                        && !n.Contains("V023", StringComparison.Ordinal)
                        && !n.Contains("V024", StringComparison.Ordinal)
                        && !n.Contains("V025", StringComparison.Ordinal)
                        && !n.Contains("V026", StringComparison.Ordinal)
                        && !n.Contains("V027", StringComparison.Ordinal)
                        && !n.Contains("V028", StringComparison.Ordinal)
                        && !n.Contains("V029", StringComparison.Ordinal)
                        && !n.Contains("V030", StringComparison.Ordinal)
                        && !n.Contains("V031", StringComparison.Ordinal)
                        && !n.Contains("V032", StringComparison.Ordinal)
                        && !n.Contains("V033", StringComparison.Ordinal)))
            .ToList();

        scripts.Should().NotBeEmpty();

        using var conn = Abrir();
        foreach (var nome in scripts)
        {
            using var stream = assembly.GetManifestResourceStream(nome)!;
            using var reader = new StreamReader(stream);
            conn.Execute(reader.ReadToEnd());
        }
    }

    private static List<string> SnapshotLicencas(NpgsqlConnection conn) =>
        conn.Query<string>(
            @"SELECT l.id::text || '|' || l.ativo::text || '|' ||
                     COALESCE(lp.data_inicio::text, '-') || '|' ||
                     COALESCE(lp.data_fim::text, '-') || '|' ||
                     COALESCE(lp.renovacao_automatica::text, '-') || '|' ||
                     COALESCE(lu.quantidade_maxima::text, '-') || '|' ||
                     COALESCE(li.quantidade_maxima::text, '-')
              FROM licenca l
              LEFT JOIN licenca_periodo    lp ON lp.licenca_id = l.id
              LEFT JOIN licenca_usuarios   lu ON lu.licenca_id = l.id
              LEFT JOIN licenca_instalacao li ON li.licenca_id = l.id
              ORDER BY l.id").ToList();

    /// <summary>
    /// Semeia vendedor (cliente) + aplicação + cliente final + licença.
    /// <paramref name="moduloFinanceiroAtivo"/> null = não gravar a flag
    /// (banco ainda sem a V012, no teste T0.7.1).
    /// </summary>
    private static VendedorSemeado SemearVendedorComLicenca(
        NpgsqlConnection conn, Guid tipoLicenca, bool? moduloFinanceiroAtivo)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var licenca = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        if (moduloFinanceiroAtivo is null)
        {
            conn.Execute(
                @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email)
                  VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email)",
                new { Id = cliente, Doc = sufixo, Email = $"vendedor{sufixo}@teste.local" });
        }
        else
        {
            conn.Execute(
                @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
                  VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Flag)",
                new { Id = cliente, Doc = sufixo, Email = $"vendedor{sufixo}@teste.local", Flag = moduloFinanceiroAtivo.Value });
        }

        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1, @Doc, @Email)",
            new { Id = clienteFinal, Cliente = cliente, Doc = sufixo, Email = $"final{sufixo}@teste.local" });

        conn.Execute(
            @"INSERT INTO aplicacao (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = tipoLicenca });

        conn.Execute(
            @"INSERT INTO licenca (id, id_cliente, id_cliente_final, id_aplicativo)
              VALUES (@Id, @Cliente, @ClienteFinal, @Aplicacao)",
            new { Id = licenca, Cliente = cliente, ClienteFinal = clienteFinal, Aplicacao = aplicacao });

        return new VendedorSemeado(cliente, licenca);
    }

    /// <summary>
    /// Contrato mensal ativo ligado à licença, com um título vencido há
    /// 90 dias — além da suspensão do padrão global mensal (15 dias).
    /// Retorna o id do título.
    /// </summary>
    private static Guid SemearContratoComTituloVencido(
        NpgsqlConnection conn, VendedorSemeado vendedor, long valorCentavos = 10_000)
    {
        var contrato = Guid.NewGuid();
        var titulo = Guid.NewGuid();

        conn.Execute(
            @"INSERT INTO contrato
                  (id, id_cliente, cliente_nome, licenca_id, tipo, periodicidade,
                   valor_periodo_centavos, quantidade_contratada, dia_vencimento, status)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', @Licenca, 'assinatura', 'mensal',
                      @Valor, 1, 10, 'ativo')",
            new { Id = contrato, Cliente = vendedor.Cliente, Licenca = vendedor.Licenca, Valor = valorCentavos });

        conn.Execute(
            @"INSERT INTO titulo (id, contrato_id, numero, tipo, valor_centavos, vencimento, status)
              VALUES (@Id, @Contrato, 1, 'periodo', @Valor, CURRENT_DATE - 90, 'aberto')",
            new { Id = titulo, Contrato = contrato, Valor = valorCentavos });

        return titulo;
    }

    private static void InserirBaixa(NpgsqlConnection conn, Guid titulo, long valorCentavos) =>
        conn.Execute(
            @"INSERT INTO baixa (titulo_id, valor_centavos, origem)
              VALUES (@Titulo, @Valor, 'teste')",
            new { Titulo = titulo, Valor = valorCentavos });

    private static string StatusTitulo(NpgsqlConnection conn, Guid titulo) =>
        conn.QuerySingle<string>(
            "SELECT status FROM titulo WHERE id = @Id", new { Id = titulo });

    private static string ReplaceDatabase(string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Database = newDatabase };
        return builder.ConnectionString;
    }

    // Stubs: licença Permanente não usa sessão/UoW no login; o log de
    // validação é fire-and-forget e não é o objeto destes testes.
    private sealed class ClockFixo : IClock
    {
        public DateTime UtcNow => new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
    }

    private sealed class LogRepoNaoUsado : IValidacaoLogRepository
    {
        public Task InserirAsync(Guid idLicenca, string tipoOperacao, string resultado,
            string? motivoErro = null, string? ipOrigem = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class SessaoRepoNaoUsado : ILicencaSessaoRepository
    {
        public Task<SessaoResult?> BuscarPorIdAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessaoResult>> ListarPorLicencaAsync(Guid idLicenca, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task EncerrarAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ContarUsuariosDistintosAtivosPorLicencaAsync(Guid idLicenca, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ContarAtivasPorUsuarioAsync(Guid idLicenca, string identificadorUsuario, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task InserirAsync(Domain.Entities.LicencaSessao sessao, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task AtualizarAtividadeAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> EncerrarSessoesInativasAsync(DateTime limiteAtividade, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnitOfWorkNaoUsado : IUnitOfWork
    {
        public IDbConnection Connection => throw new NotSupportedException();
        public IDbTransaction Transaction => throw new NotSupportedException();
        public Task BeginAsync(IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task RollbackAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
