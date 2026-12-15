using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Credenciais do provedor Pix por vendedor com
/// PostgreSQL real (Fase 4, tarefa 4.2, issue #297,
/// decisões G3/G7). Cobre T4.2.1 da spec:
///
///   credencial salva criptografada (o banco não tem
///   o valor em claro) e nunca devolvida — status só
///   traz estado e datas; teste de conexão ao salvar
///   com provedor dublê; ambiente ativo um só, com
///   produção travada até a credencial de produção
///   testar com sucesso; substituir zera o teste;
///   remover volta ao "sem Pix, baixa manual";
///   isolamento entre vendedores e flag desligada
///   sem vazar; trilha de tudo, sem valor.
///
/// Credenciais aqui são falsas e óbvias
/// ("token-falso-..."), provedor é dublê — CI nunca
/// chama o Mercado Pago de verdade.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection.
/// </summary>
[Trait("Category", "Integration")]
public class CredencialProvedorTests : IDisposable
{
    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly CredencialProvedorProtector _protetor =
        new(new EphemeralDataProtectionProvider());
    private bool _disposed;

    public CredencialProvedorTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_credencial_{Guid.NewGuid():N}";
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

    // T4.2.1 — salvar criptografa, testa a conexão e
    // devolve só estado; o banco não guarda o valor
    // em claro em coluna nenhuma, e a trilha também
    // não.
    [Fact]
    public async Task T421_SalvaCriptografadaENuncaDevolve()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var usuario = SemearUsuario(conn, vendedor);
        var provedor = new ProvedorFalso { ConexaoOk = true };

        var salva = (await SalvarAsync(
                provedor, vendedor, usuario,
                AmbienteProvedor.Teste,
                "token-falso-teste", "segredo-falso-teste"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>()
            .Subject;
        salva.ConexaoTestada.Should().BeTrue();
        salva.ErroConexao.Should().BeNull();
        provedor.UltimaCredencialTestada.Should().NotBeNull();
        provedor.UltimaCredencialTestada!.AccessToken
            .Should().Be("token-falso-teste");

        var teste = salva.Status.Credenciais
            .Single(c => c.Ambiente == "teste");
        teste.Configurada.Should().BeTrue();
        teste.ConexaoTestadaEm.Should().NotBeNull();
        salva.Status.AmbienteAtivo.Should().BeNull();
        System.Text.Json.JsonSerializer
            .Serialize(salva.Status)
            .Should().NotContain("token-falso")
            .And.NotContain("segredo-falso");

        // No banco, só o protegido — e ele abre de
        // volta com a finalidade certa.
        var linha = conn.QuerySingle<LinhaBanco>(
            @"SELECT access_token_protegido AS Token,
                     segredo_webhook_protegido AS Segredo
              FROM credencial_provedor
              WHERE id_cliente = @Id AND ambiente = 'teste'",
            new { Id = vendedor });
        linha.Token.Should().NotContain("token-falso");
        linha.Segredo.Should().NotContain("segredo-falso");
        _protetor.Desproteger(linha.Token)
            .Should().Be("token-falso-teste");
        _protetor.Desproteger(linha.Segredo)
            .Should().Be("segredo-falso-teste");

        EventosTrilha(conn, vendedor,
            "credencial_provedor_cadastrada").Should().Be(1);
        conn.QuerySingle<string>(
            @"SELECT descricao || COALESCE(dados_depois::text, '')
              FROM evento_trilha
              WHERE id_cliente = @Id
                AND tipo_evento =
                    'credencial_provedor_cadastrada'",
            new { Id = vendedor })
            .Should().NotContain("token-falso")
            .And.NotContain("segredo-falso");
        conn.QuerySingle<Guid?>(
            @"SELECT ator_usuario_id FROM evento_trilha
              WHERE id_cliente = @Id
                AND tipo_evento =
                    'credencial_provedor_cadastrada'",
            new { Id = vendedor }).Should().Be(usuario);
    }

    // T4.2.1/G7 — ambiente ativo um só: teste ativa
    // com credencial cadastrada; produção sem
    // credencial ou sem teste com sucesso é recusada;
    // testada, ativa. Substituir a credencial de
    // produção com teste falhando zera o teste e a
    // trava volta.
    [Fact]
    public async Task T421_AmbienteUnicoEProducaoSoTestada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var provedor = new ProvedorFalso { ConexaoOk = true };

        // Sem credencial nenhuma: nenhum ambiente ativa.
        (await TrocarAsync(vendedor, AmbienteProvedor.Teste))
            .Should().BeOfType<
                TrocarAmbienteProvedorResult.Invalido>();

        await SalvarAsync(
            provedor, vendedor, null, AmbienteProvedor.Teste,
            "token-falso-teste", "segredo-falso-teste");
        var emTeste = (await TrocarAsync(
                vendedor, AmbienteProvedor.Teste))
            .Should().BeOfType<
                TrocarAmbienteProvedorResult.Sucesso>()
            .Subject.Status;
        emTeste.AmbienteAtivo.Should().Be("teste");

        // Produção cadastrada mas com teste falhando:
        // salva, mas não ativa.
        provedor.ConexaoOk = false;
        var producaoFalha = (await SalvarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Producao,
                "token-falso-producao",
                "segredo-falso-producao"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>()
            .Subject;
        producaoFalha.ConexaoTestada.Should().BeFalse();
        producaoFalha.ErroConexao.Should().NotBeNullOrEmpty();
        (await TrocarAsync(vendedor, AmbienteProvedor.Producao))
            .Should().BeOfType<
                TrocarAmbienteProvedorResult.Invalido>();

        // Testar de novo, agora com sucesso, libera.
        provedor.ConexaoOk = true;
        var testada = (await TestarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Producao))
            .Should().BeOfType<
                TestarCredencialProvedorResult.Sucesso>()
            .Subject;
        testada.ConexaoTestada.Should().BeTrue();
        // O teste usou a credencial guardada, sem o
        // vendedor colar de novo.
        provedor.UltimaCredencialTestada!.AccessToken
            .Should().Be("token-falso-producao");
        var emProducao = (await TrocarAsync(
                vendedor, AmbienteProvedor.Producao))
            .Should().BeOfType<
                TrocarAmbienteProvedorResult.Sucesso>()
            .Subject.Status;
        emProducao.AmbienteAtivo.Should().Be("producao");

        // Trocar para o mesmo ambiente é no-op sem
        // trilha nova.
        var trocasAntes = EventosTrilha(conn, vendedor,
            "ambiente_provedor_alterado");
        trocasAntes.Should().Be(2);
        (await TrocarAsync(vendedor, AmbienteProvedor.Producao))
            .Should().BeOfType<
                TrocarAmbienteProvedorResult.Sucesso>();
        EventosTrilha(conn, vendedor,
            "ambiente_provedor_alterado")
            .Should().Be(trocasAntes);

        // Substituir produção com teste falhando zera
        // o teste anterior: a trava volta a valer para
        // uma próxima ativação.
        provedor.ConexaoOk = false;
        var substituida = (await SalvarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Producao,
                "token-falso-producao-2",
                "segredo-falso-producao-2"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>()
            .Subject;
        substituida.Status.Credenciais
            .Single(c => c.Ambiente == "producao")
            .ConexaoTestadaEm.Should().BeNull();
        EventosTrilha(conn, vendedor,
            "credencial_provedor_substituida").Should().Be(1);
    }

    // T4.2.1 — remover volta ao sem-Pix; isolamento
    // entre vendedores; flag desligada some sem
    // vazar; validação recusa vazio/longo/controle
    // sem gravar nada.
    [Fact]
    public async Task T421_RemoverIsolamentoFlagEValidacao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        var provedor = new ProvedorFalso { ConexaoOk = true };

        await SalvarAsync(
            provedor, vendedor, null, AmbienteProvedor.Teste,
            "token-falso-teste", "segredo-falso-teste");
        await TrocarAsync(vendedor, AmbienteProvedor.Teste);

        // Outro vendedor não vê nem remove a alheia.
        var statusOutro = (await ObterAsync(outro))
            .Should().BeOfType<ObterProvedorPixResult.Sucesso>()
            .Subject.Status;
        statusOutro.Credenciais
            .Should().OnlyContain(c => !c.Configurada);
        (await RemoverAsync(outro, null, AmbienteProvedor.Teste))
            .Should().BeOfType<
                RemoverCredencialProvedorResult
                    .NaoEncontrada>();

        // Validação: nada grava.
        (await SalvarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Producao, " ", "segredo"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.Invalido>();
        (await SalvarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Producao,
                new string('t', 513), "segredo"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.Invalido>();
        (await SalvarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Producao,
                "token\nfalso", "segredo"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.Invalido>();
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM credencial_provedor
              WHERE id_cliente = @Id",
            new { Id = vendedor }).Should().Be(1);

        // Remover a ativa: estado volta a sem
        // credencial configurada (fatura sem Pix,
        // baixa manual), com trilha.
        var removida = (await RemoverAsync(
                vendedor, null, AmbienteProvedor.Teste))
            .Should().BeOfType<
                RemoverCredencialProvedorResult.Sucesso>()
            .Subject.Status;
        removida.Credenciais
            .Single(c => c.Ambiente == "teste")
            .Configurada.Should().BeFalse();
        EventosTrilha(conn, vendedor,
            "credencial_provedor_removida").Should().Be(1);
        (await RemoverAsync(vendedor, null, AmbienteProvedor.Teste))
            .Should().BeOfType<
                RemoverCredencialProvedorResult
                    .NaoEncontrada>();

        // Flag desligada depois de configurar: some
        // sem vazar (cria com a flag ligada, desliga
        // depois, padrão das fases anteriores).
        await SalvarAsync(
            provedor, vendedor, null, AmbienteProvedor.Teste,
            "token-falso-teste", "segredo-falso-teste");
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = vendedor });
        (await ObterAsync(vendedor))
            .Should().BeOfType<
                ObterProvedorPixResult.ModuloInativo>();
        (await SalvarAsync(
                provedor, vendedor, null,
                AmbienteProvedor.Teste,
                "token-falso", "segredo-falso"))
            .Should().BeOfType<
                SalvarCredencialProvedorResult.ModuloInativo>();
        (await TrocarAsync(vendedor, AmbienteProvedor.Teste))
            .Should().BeOfType<
                TrocarAmbienteProvedorResult.ModuloInativo>();
    }

    private DbConnectionFactory Factory() =>
        new(_connectionString);

    private async Task<ObterProvedorPixResult> ObterAsync(
        Guid vendedor)
    {
        var factory = Factory();
        return await new ObterProvedorPixHandler(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory))
            .HandleAsync(vendedor);
    }

    private async Task<SalvarCredencialProvedorResult>
        SalvarAsync(
            ProvedorFalso provedor, Guid vendedor,
            Guid? usuario, AmbienteProvedor ambiente,
            string? token, string? segredo)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        return await new SalvarCredencialProvedorHandler(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory),
                _protetor, provedor, uow)
            .HandleAsync(
                vendedor, usuario, ambiente, token, segredo);
    }

    private async Task<RemoverCredencialProvedorResult>
        RemoverAsync(
            Guid vendedor, Guid? usuario,
            AmbienteProvedor ambiente)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        return await new RemoverCredencialProvedorHandler(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory), uow)
            .HandleAsync(vendedor, usuario, ambiente);
    }

    private async Task<TestarCredencialProvedorResult>
        TestarAsync(
            ProvedorFalso provedor, Guid vendedor,
            Guid? usuario, AmbienteProvedor ambiente)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        return await new TestarCredencialProvedorHandler(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory),
                _protetor, provedor, uow)
            .HandleAsync(vendedor, usuario, ambiente);
    }

    private async Task<TrocarAmbienteProvedorResult>
        TrocarAsync(Guid vendedor, AmbienteProvedor ambiente)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        return await new TrocarAmbienteProvedorHandler(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory), uow)
            .HandleAsync(vendedor, null, ambiente);
    }

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid vendedor, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE id_cliente = @Id AND tipo_evento = @Tipo",
            new { Id = vendedor, Tipo = tipo });

    private static Guid SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo)
    {
        var cliente = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 2, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente,
                Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
            });
        return cliente;
    }

    private static Guid SemearUsuario(
        NpgsqlConnection conn, Guid cliente)
    {
        var usuario = Guid.NewGuid();
        var sufixo = usuario.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO usuario (id, id_cliente, nome, senha_hash, email)
              VALUES (@Id, @Cliente, 'Admin Teste', 'hash-teste', @Email)",
            new
            {
                Id = usuario, Cliente = cliente,
                Email = $"admin{sufixo}@teste.local",
            });
        return usuario;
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

    public sealed record LinhaBanco(string Token, string Segredo);

    /// <summary>
    /// Dublê do provedor: só o teste de conexão é
    /// exercitado nesta tarefa; o resto responde erro
    /// traduzido se alguém chamar fora da fronteira.
    /// </summary>
    private sealed class ProvedorFalso : IProvedorPix
    {
        public bool ConexaoOk { get; set; }
        public CredencialProvedor? UltimaCredencialTestada
        {
            get;
            private set;
        }

        public string Nome => "mercado_pago";

        public Task<ResultadoProvedor<bool>> TestarConexaoAsync(
            CredencialProvedor credencial,
            CancellationToken cancellationToken = default)
        {
            UltimaCredencialTestada = credencial;
            return Task.FromResult(ConexaoOk
                ? ResultadoProvedor.Ok(true)
                : ResultadoProvedor.Falha<bool>(
                    new ErroProvedor(
                        TipoErroProvedor.CredencialInvalida,
                        "Credencial recusada pelo provedor.",
                        401, null)));
        }

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CriarCobrancaAsync(
                CredencialProvedor credencial,
                NovaCobrancaPix cobranca,
                CancellationToken cancellationToken = default) =>
            throw new NotSupportedException(
                "Cobrança é a tarefa 4.3.");

        public Task<ResultadoProvedor<CobrancaProvedor>>
            ConsultarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default) =>
            throw new NotSupportedException(
                "Consulta é a tarefa 4.4/4.6.");

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CancelarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default) =>
            throw new NotSupportedException(
                "Cancelamento é a tarefa 4.3.");

        public bool ValidarAssinaturaWebhook(
            string segredoWebhook, string idRecurso,
            string? idRequisicao,
            string? cabecalhoAssinatura) =>
            throw new NotSupportedException(
                "Webhook é a tarefa 4.4.");
    }
}
