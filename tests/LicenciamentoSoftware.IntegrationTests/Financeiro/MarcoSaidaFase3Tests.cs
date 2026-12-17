using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using LicenciamentoSoftware.Infrastructure.Pdf;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// T3.7.1 — Marco de saída da Fase 3 (spec seção 8):
/// um contrato roda um ciclo completo sem toque
/// manual — título gerado, fatura emitida e avisos
/// enviados — e o vendedor só intervém para confirmar
/// estágios duros e renegociar (a baixa continua
/// manual nesta fase; o Pix é a Fase 4). Provado nos
/// caminhos de produção, com PostgreSQL real, e-mail
/// capturado por dublê (nunca SMTP de verdade),
/// idempotência em cada job (rodar duas vezes = mesmo
/// resultado) e trilha completa do ciclo.
///
/// Exemplo datado (datas passadas e determinísticas):
/// mensal de 3 x R$ 90,00 = R$ 270,00, início
/// 01/01/2025, vencimento dia 10, antecedência de 10
/// dias (F2). Quitado o título de janeiro, fevereiro
/// nasce sozinho em 31/01 com a fatura
/// 02/2025/12345678000190/00002, os avisos saem em
/// 05/02 e 10/02 com o PDF anexado, a baixa manual
/// quita em 10/02 e março repete o ciclo sozinho a
/// partir de 28/02.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection.
/// </summary>
[Trait("Category", "Integration")]
public class MarcoSaidaFase3Tests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public MarcoSaidaFase3Tests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_marco3_{Guid.NewGuid():N}";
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

    // T3.7.1 — ciclo completo sem toque manual, duas
    // vezes seguidas: o job gera o título do período
    // com a fatura junto, os avisos saem nos marcos
    // com o PDF anexado (sem link público, F4), a
    // baixa manual quita e o ciclo seguinte repete.
    // Rodar cada job de novo no mesmo dia não duplica
    // título, fatura, aviso nem trilha.
    [Fact]
    public async Task T371_CicloCompletoSemToqueManual_Repete()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, new DateTime(2025, 1, 1));
        contrato.AntecedenciaGeracaoDias.Should().Be(10);
        var falso = new EmailFalso();

        // Janeiro quitado na largada: daqui em diante o
        // único toque do vendedor é a baixa de cada
        // ciclo (Pix é a Fase 4).
        var janeiro = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        janeiro.Vencimento.Should().Be(new DateTime(2025, 1, 1));
        await BaixarAsync(
            vendedor.Cliente, janeiro.Id, 27_000,
            new DateTime(2025, 1, 1));

        // 31/01/2025: faltam 10 dias para 10/02 — o
        // título de fevereiro nasce sozinho, com a
        // fatura junto. Rodar de novo é no-op.
        var geracaoFev = await RodarGeracaoAsync(
            new DateTime(2025, 1, 31));
        geracaoFev.TitulosGerados.Should().Be(1);
        geracaoFev.Falhas.Should().Be(0);
        (await RodarGeracaoAsync(new DateTime(2025, 1, 31)))
            .TitulosGerados.Should().Be(0);

        var fevereiro = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Single(t => t.Numero == 2);
        fevereiro.Vencimento.Should().Be(new DateTime(2025, 2, 10));
        fevereiro.ValorCentavos.Should().Be(27_000);
        var faturaFev = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.TituloId == fevereiro.Id);
        faturaFev.Numero.Should()
            .Be("02/2025/12345678000190/00002");
        // Status derivado usa o relógio real da leitura:
        // em 31/01/2025 ela estava a vencer, mas lida
        // hoje (datas do exemplo no passado) o título
        // aberto de 10/02/2025 aparece vencido — o que
        // o ciclo prova é a geração e o primeiro envio.
        faturaFev.Status.Should().Be("vencida");
        faturaFev.PrimeiroEnvioEm.Should().BeNull();

        // Avisos nos marcos, com o PDF da fatura
        // anexado e sem link: 05/02 (5 dias antes) e
        // 10/02 (vencimento), cada um uma vez só.
        (await RodarAvisosAsync(falso, new DateTime(2025, 2, 5)))
            .Enviados.Should().Be(1);
        (await RodarAvisosAsync(falso, new DateTime(2025, 2, 5)))
            .Enviados.Should().Be(0);
        (await RodarAvisosAsync(falso, new DateTime(2025, 2, 10)))
            .Enviados.Should().Be(1);
        (await RodarAvisosAsync(falso, new DateTime(2025, 2, 10)))
            .Enviados.Should().Be(0);
        falso.Enviados.Should().HaveCount(2);
        falso.Enviados.Should().AllSatisfy(email =>
        {
            email.NomeRemetente.Should()
                .Be("Vendedor Teste via LicenseManager");
            email.CorpoHtml.Should().Contain(
                "02/2025/12345678000190/00002");
            email.CorpoHtml.Should().Contain("R$ 270,00");
            email.CorpoHtml.Should().Contain("10/02/2025");
            email.CorpoHtml.Should().NotContain("http");
            var anexo = email.Anexos.Should()
                .ContainSingle().Subject;
            anexo.NomeArquivo.Should().Be(
                "fatura-02-2025-12345678000190-00002.pdf");
            anexo.ContentType.Should().Be("application/pdf");
            System.Text.Encoding.ASCII
                .GetString(anexo.Conteudo.Span[..4])
                .Should().Be("%PDF");
        });
        (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Id == faturaFev.Id)
            .PrimeiroEnvioEm.Should().NotBeNull();

        // Baixa manual quita fevereiro: a fatura
        // acompanha o título e mostra paga, saldo zero.
        await BaixarAsync(
            vendedor.Cliente, fevereiro.Id, 27_000,
            new DateTime(2025, 2, 10));
        var faturaFevPaga = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Id == faturaFev.Id);
        faturaFevPaga.Status.Should().Be("paga");
        faturaFevPaga.SaldoCentavos.Should().Be(0);

        // O ciclo seguinte repete sozinho: março nasce
        // em 28/02 (10 dias antes de 10/03) com fatura,
        // avisos em 05/03 e 10/03, baixa quita.
        (await RodarGeracaoAsync(new DateTime(2025, 2, 28)))
            .TitulosGerados.Should().Be(1);
        (await RodarGeracaoAsync(new DateTime(2025, 2, 28)))
            .TitulosGerados.Should().Be(0);
        var marco = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Single(t => t.Numero == 3);
        marco.Vencimento.Should().Be(new DateTime(2025, 3, 10));
        var faturaMar = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.TituloId == marco.Id);
        faturaMar.Numero.Should()
            .Be("03/2025/12345678000190/00003");

        (await RodarAvisosAsync(falso, new DateTime(2025, 3, 5)))
            .Enviados.Should().Be(1);
        (await RodarAvisosAsync(falso, new DateTime(2025, 3, 10)))
            .Enviados.Should().Be(1);
        falso.Enviados.Should().HaveCount(4);
        falso.Enviados[3].CorpoHtml.Should().Contain(
            "03/2025/12345678000190/00003");
        await BaixarAsync(
            vendedor.Cliente, marco.Id, 27_000,
            new DateTime(2025, 3, 10));
        (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Id == faturaMar.Id)
            .Status.Should().Be("paga");

        // Trilha completa do ciclo, sem duplicata:
        // 3 títulos e 3 faturas (janeiro + 2 ciclos
        // automáticos), 2 gerações automáticas com ator
        // sistema e 4 avisos nos marcos certos.
        (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().HaveCount(3);
        (await FaturasAsync(vendedor.Cliente)).Should().HaveCount(3);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'titulo_gerado'
                AND ator = 'sistema'
                AND dados_depois->>'Origem' = 'automática'",
            new { Id = contrato.Id }).Should().Be(2);
        EventosTrilha(conn, contrato.Id, "fatura_emitida")
            .Should().Be(3);
        EventosTrilha(conn, contrato.Id, "aviso_cobranca")
            .Should().Be(4);
        conn.Query<string>(
            @"SELECT marco FROM aviso_cobranca
              WHERE contrato_id = @Id
              ORDER BY data_marco, criado_em, id",
            new { Id = contrato.Id }).AsList().Should().Equal(
            "antes_vencimento", "vencimento",
            "antes_vencimento", "vencimento");
    }

    // T3.7.1 + H2 (estágio duro) — sem pagamento, as
    // transições 1/2, os avisos e, desde a tarefa 5.4, o
    // estágio restritivo (3) acontecem sozinhos: o job das
    // 00:55 aplica depois do aviso de tolerância, mesmo
    // no modo histórico "manual", sem confirmação.
    [Fact]
    public async Task T371_EstagioDuroAutomaticoDepoisDoAviso()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, new DateTime(2025, 3, 2));
        contrato.ModoAplicacaoEstagios.Should().Be("manual");
        var falso = new EmailFalso();

        // Vencimento 02/03; 03/03 estágio 1 e 04/03
        // estágio 2 detectados e registrados sozinhos,
        // uma vez cada.
        (await RodarDeteccaoAsync(new DateTime(2025, 3, 3)))
            .TransicoesRegistradas.Should().Be(1);
        (await RodarDeteccaoAsync(new DateTime(2025, 3, 3)))
            .TransicoesRegistradas.Should().Be(0);
        (await RodarDeteccaoAsync(new DateTime(2025, 3, 4)))
            .TransicoesRegistradas.Should().Be(1);
        EventosTrilha(conn, contrato.Id, "transicao_estagio")
            .Should().Be(2);

        // Avisos de vencido (03/03) e tolerância
        // (07/03, véspera útil do restrito de sábado
        // 08/03) saem sozinhos, com PDF anexado.
        (await RodarAvisosAsync(falso, new DateTime(2025, 3, 3)))
            .Enviados.Should().Be(1);
        (await RodarAvisosAsync(falso, new DateTime(2025, 3, 7)))
            .Enviados.Should().Be(1);
        falso.Enviados.Should().HaveCount(2);
        falso.Enviados.Should().AllSatisfy(email =>
            email.Anexos.Should().ContainSingle());

        // 08/03: restrito calculado (3); antes do job da
        // 5.4 o aplicado ainda é tolerância, sem aguardar
        // clique. O aviso de tolerância real de 07/03 é a
        // guarda que libera a aplicação automática.
        (await RodarDeteccaoAsync(new DateTime(2025, 3, 8)))
            .TransicoesRegistradas.Should().Be(0);
        var aguardando = await ReguaAsync(
            vendedor.Cliente, contrato.Id,
            new DateTime(2025, 3, 8));
        aguardando.Estagio.Should().Be(3);
        aguardando.EstagioAplicado.Should().Be(2);
        aguardando.AguardandoConfirmacao.Should().BeFalse();

        (await RodarAplicacaoAsync(new DateTime(2025, 3, 8)))
            .Aplicados.Should().Be(1);
        EventosTrilha(conn, contrato.Id, "estagio_aplicado_automatico")
            .Should().Be(1);

        // Confirmar à mão virou no-op de compatibilidade.
        var confirmada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 3,
                "Restringir até regularizar",
                new DateTime(2025, 3, 8)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>()
            .Subject.Regua;
        confirmada.EstagioAplicado.Should().Be(3);
    }

    private sealed class EmailFalso : IEmailService
    {
        public List<EmailCobranca> Enviados { get; } = [];

        public Task EnviarAsync(
            string destinatario, string assunto, string corpoHtml,
            CancellationToken cancellationToken = default)
        {
            _ = destinatario;
            _ = assunto;
            _ = corpoHtml;
            _ = cancellationToken;
            throw new NotSupportedException(
                "Cobrança usa EnviarCobrancaAsync.");
        }

        public Task EnviarCobrancaAsync(
            EmailCobranca email,
            CancellationToken cancellationToken = default)
        {
            Enviados.Add(email);
            return Task.CompletedTask;
        }
    }

    private ContratoRepository Repo() =>
        new(new DbConnectionFactory(_connectionString));

    private async Task<GeracaoAutomaticaTitulosResultado>
        RodarGeracaoAsync(DateTime dataReferencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new GeracaoAutomaticaTitulosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<GeracaoAutomaticaTitulosService>.Instance);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<AvisosCobrancaResultado> RodarAvisosAsync(
        EmailFalso falso, DateTime dataReferencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AvisosCobrancaService(
            new ContratoRepository(factory),
            falso,
            new PdfSharpFaturaPdfGerador(),
            () => new UnitOfWork(factory),
            NullLogger<AvisosCobrancaService>.Instance);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<DeteccaoEstagiosAutomaticosResultado>
        RodarDeteccaoAsync(DateTime dataReferencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new DeteccaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<DeteccaoEstagiosAutomaticosService>.Instance);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<AplicacaoEstagiosAutomaticosResultado>
        RodarAplicacaoAsync(DateTime dataReferencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AplicacaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<AplicacaoEstagiosAutomaticosService>.Instance);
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

    private async Task<IReadOnlyList<FaturaResult>> FaturasAsync(
        Guid vendedor)
    {
        var resultado = await new ListarFaturasHandler(Repo())
            .HandleAsync(vendedor, null, null, null, 1, 100);
        return resultado.Should()
            .BeOfType<ListarFaturasResult.Sucesso>()
            .Subject.Pagina.Itens;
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

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(Repo());
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<ConfirmarEstagioResult> ConfirmarAsync(
        Guid vendedor, Guid contratoId, int estagio, string motivo,
        DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ConfirmarEstagioHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId, estagio, motivo, referencia);
    }

    private async Task<ContratoDetalheResult>
        CriarContratoMensalAsync(
            NpgsqlConnection conn, VendedorSemeado vendedor,
            DateTime inicio)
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
                DataInicio: inicio,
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
