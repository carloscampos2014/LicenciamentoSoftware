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
/// Taxa de recuperação e renovações com PostgreSQL
/// real (Fase 5, tarefa 5.3, issue #305; decisões H3
/// e H6). Referência determinística: 16/12/2026, então
/// a coorte vai de julho a dezembro de 2026, mês mais
/// recente primeiro. A taxa é a dos títulos que
/// VENCERAM no mês resolvidos em até 30 dias de cada
/// vencimento (H3, substituindo a leitura da issue):
/// R$ 1.000 vencidos em outubro, R$ 700 resolvidos no
/// prazo, 70% por valor com a taxa por quantidade ao
/// lado; dia 30 conta, dia 31 não, parcial não
/// resolve, renegociado no prazo conta. Mês ainda
/// aberto aparece "em apuração" (A4). Renovações dos
/// próximos 60 dias ordenadas por data, anual em
/// destaque, suspenso marcado, cancelado fora.
/// </summary>
[Trait("Category", "Integration")]
public class TaxaRecuperacaoTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Referencia =
        new(2026, 12, 16);

    // Régua do teste: carência 5, restrito depois da
    // carência, suspensão aos 30, cancelamento aos 90,
    // encargos zerados para a baixa integral fechar no
    // principal exato (zero desliga o encargo, E3).
    private static readonly ReguaEscolha ReguaSemEncargos = new(
        DiasCarencia: 5,
        DiasAteRestrito: 6,
        DiasAteSuspensao: 30,
        PrazoXDias: 30,
        DiasAteCancelamento: 90,
        MultaPercentual: 0,
        JurosMensalPercentual: 0);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public TaxaRecuperacaoTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_taxa_{Guid.NewGuid():N}";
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

    // T5.3.1 (exemplo H3) — outubro fechado: venceram
    // R$ 1.000 em 5 títulos; resolvidos em até 30 dias
    // de cada vencimento foram R$ 700 em 3 títulos
    // (baixa integral, baixa no dia 30 e renegociação
    // no prazo): 70% por valor, 60% por quantidade.
    // Baixa integral no dia 31 e baixa parcial não
    // contam; título cancelado fica fora da coorte.
    [Fact]
    public async Task T531_ExemploH3_70PorCentoValorEQuantidadeDia31Fora()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var contrato = await CriarContratoAsync(
            conn, vendedor, "Cliente Coorte Outubro",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 9, 1));

        // R$ 400 vencidos em 05/10, baixados em 20/10.
        var pagoNoPrazo = SemearTitulo(conn, contrato,
            numero: 1, tipo: "periodo", valorCentavos: 40_000,
            vencimento: new DateTime(2026, 10, 5),
            status: "aberto");
        await BaixarAsync(vendedor.Cliente, pagoNoPrazo,
            new DateTime(2026, 10, 20), 40_000, quitou: true);

        // R$ 200 vencidos em 01/10, baixados em 31/10:
        // dia 30, dentro da janela.
        var pagoDia30 = SemearTitulo(conn, contrato,
            numero: 2, tipo: "periodo", valorCentavos: 20_000,
            vencimento: new DateTime(2026, 10, 1),
            status: "aberto");
        await BaixarAsync(vendedor.Cliente, pagoDia30,
            new DateTime(2026, 10, 31), 20_000, quitou: true);

        // R$ 100 vencidos em 10/10, renegociados em
        // 25/10: o acordo nasceu dentro da janela.
        var renegociado = SemearTitulo(conn, contrato,
            numero: 3, tipo: "periodo", valorCentavos: 10_000,
            vencimento: new DateTime(2026, 10, 10),
            status: "renegociado");
        SemearAcordoRenegociacao(conn, contrato,
            numero: 1, valorCentavos: 10_000,
            vencimento: new DateTime(2027, 1, 10),
            tituloOrigemId: renegociado,
            criadoEm: "2026-10-25T12:00:00-03:00");

        // R$ 200 vencidos em 01/10, baixados em 01/11:
        // dia 31, fora da janela — não conta.
        var pagoDia31 = SemearTitulo(conn, contrato,
            numero: 4, tipo: "periodo", valorCentavos: 20_000,
            vencimento: new DateTime(2026, 10, 1),
            status: "aberto");
        await BaixarAsync(vendedor.Cliente, pagoDia31,
            new DateTime(2026, 11, 1), 20_000, quitou: true);

        // R$ 100 vencidos em 15/10 com parcial de R$ 40
        // no prazo: parcial não é resolução.
        var parcial = SemearTitulo(conn, contrato,
            numero: 5, tipo: "periodo", valorCentavos: 10_000,
            vencimento: new DateTime(2026, 10, 15),
            status: "aberto");
        await BaixarAsync(vendedor.Cliente, parcial,
            new DateTime(2026, 10, 20), 4_000, quitou: false);

        // Cancelado vencido em outubro não entra na
        // coorte: não é cobrança que a régua recupera.
        SemearTitulo(conn, contrato,
            numero: 6, tipo: "periodo", valorCentavos: 99_900,
            vencimento: new DateTime(2026, 10, 20),
            status: "cancelado");

        var painel = await PainelAsync(vendedor.Cliente);

        painel.DataReferencia.Should().Be(Referencia);
        painel.Meses.Should().HaveCount(6);
        painel.Meses[0].Mes.Should().Be(new DateTime(2026, 12, 1));
        painel.Meses[^1].Mes.Should().Be(new DateTime(2026, 7, 1));

        var outubro = Mes(painel, 2026, 10);
        outubro.ValorVencidoCentavos.Should().Be(100_000);
        outubro.ValorResolvidoCentavos.Should().Be(70_000);
        outubro.QuantidadeTitulos.Should().Be(5);
        outubro.QuantidadeResolvidos.Should().Be(3);
        outubro.TaxaValorPercentual.Should().Be(70m);
        outubro.TaxaQuantidadePercentual.Should().Be(60m);
        // Outubro fechou: a janela do último dia
        // (31/10 + 30 dias) já passou em 16/12.
        outubro.EmApuracao.Should().BeFalse();

        // Novembro e dezembro ainda estão em apuração
        // (A4); setembro fechou sem título, sem taxa.
        Mes(painel, 2026, 11).EmApuracao.Should().BeTrue();
        Mes(painel, 2026, 12).EmApuracao.Should().BeTrue();
        var setembro = Mes(painel, 2026, 9);
        setembro.EmApuracao.Should().BeFalse();
        setembro.QuantidadeTitulos.Should().Be(0);
        setembro.TaxaValorPercentual.Should().BeNull();
        setembro.TaxaQuantidadePercentual.Should().BeNull();
    }

    // T5.3.1 (mês corrente em apuração) — dezembro
    // mostra os números marcados: título que ainda não
    // venceu e cancelado ficam fora da coorte do mês.
    // Renegociação tardia (35 dias) não resolve a
    // coorte de novembro, que também segue em apuração
    // porque a janela do fim do mês fecha em 30/12.
    [Fact]
    public async Task T531_MesCorrenteEmApuracaoERenegociadoTardio()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var contrato = await CriarContratoAsync(
            conn, vendedor, "Cliente Mes Corrente",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 9, 1));

        // Dezembro: R$ 100 vencidos em 01/12 e pagos em
        // 10/12; R$ 100 vencidos em 05/12 ainda abertos.
        var pagoDezembro = SemearTitulo(conn, contrato,
            numero: 1, tipo: "periodo", valorCentavos: 10_000,
            vencimento: new DateTime(2026, 12, 1),
            status: "aberto");
        await BaixarAsync(vendedor.Cliente, pagoDezembro,
            new DateTime(2026, 12, 10), 10_000, quitou: true);
        SemearTitulo(conn, contrato,
            numero: 2, tipo: "periodo", valorCentavos: 10_000,
            vencimento: new DateTime(2026, 12, 5),
            status: "aberto");
        // Ainda não venceu na referência (20/12) e
        // cancelado: nenhum dos dois entra na coorte.
        SemearTitulo(conn, contrato,
            numero: 3, tipo: "periodo", valorCentavos: 50_000,
            vencimento: new DateTime(2026, 12, 20),
            status: "aberto");
        SemearTitulo(conn, contrato,
            numero: 4, tipo: "periodo", valorCentavos: 70_000,
            vencimento: new DateTime(2026, 12, 2),
            status: "cancelado");

        // Novembro: R$ 300 vencidos em 10/11,
        // renegociados só em 15/12 (35 dias) — fora.
        var renegociadoTardio = SemearTitulo(conn, contrato,
            numero: 5, tipo: "periodo", valorCentavos: 30_000,
            vencimento: new DateTime(2026, 11, 10),
            status: "renegociado");
        SemearAcordoRenegociacao(conn, contrato,
            numero: 1, valorCentavos: 30_000,
            vencimento: new DateTime(2027, 1, 10),
            tituloOrigemId: renegociadoTardio,
            criadoEm: "2026-12-15T12:00:00-03:00");

        var painel = await PainelAsync(vendedor.Cliente);

        var dezembro = Mes(painel, 2026, 12);
        dezembro.EmApuracao.Should().BeTrue();
        dezembro.ValorVencidoCentavos.Should().Be(20_000);
        dezembro.ValorResolvidoCentavos.Should().Be(10_000);
        dezembro.QuantidadeTitulos.Should().Be(2);
        dezembro.QuantidadeResolvidos.Should().Be(1);
        dezembro.TaxaValorPercentual.Should().Be(50m);
        dezembro.TaxaQuantidadePercentual.Should().Be(50m);

        var novembro = Mes(painel, 2026, 11);
        novembro.EmApuracao.Should().BeTrue();
        novembro.ValorVencidoCentavos.Should().Be(30_000);
        novembro.ValorResolvidoCentavos.Should().Be(0);
        novembro.TaxaValorPercentual.Should().Be(0m);
        novembro.TaxaQuantidadePercentual.Should().Be(0m);
    }

    // T5.3.1 (renovações H6) — próximos 60 dias
    // ordenados por data: suspenso renovando em 4 dias
    // marcado, anual de R$ 3.000 renovando em 45 dias
    // em destaque, trimestral a exatos 60 dias dentro;
    // 61 dias, cancelado e encerrado fora.
    [Fact]
    public async Task T531_Renovacoes60DiasAnualDestaqueSuspensoCanceladoFora()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);

        // Suspenso: mensal desde 20/11/2026 renova em
        // 20/12 (4 dias); título vencido há 40 dias com a
        // aplicação automática do estágio 4 gravada pelo
        // job da tarefa 5.4 (H2).
        var suspenso = await CriarContratoAsync(
            conn, vendedor, "Cliente Suspenso",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 11, 20),
            modoAplicacaoEstagios: "automatico");
        SemearTitulo(conn, suspenso,
            numero: 1, tipo: "periodo", valorCentavos: 10_000,
            vencimento: Referencia.AddDays(-40),
            status: "aberto");
        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem)
              VALUES (@Id, 4, 'Aplicação automática (teste)',
                      'automatica')",
            new { Id = suspenso });

        // Anual de R$ 3.000 (R$ 250 x 12) desde
        // 30/01/2026 renova em 30/01/2027 (45 dias).
        var anual = await CriarContratoAsync(
            conn, vendedor, "Cliente Anual",
            periodicidade: "anual",
            precoUnitarioCentavos: 25_000,
            dataInicio: new DateTime(2026, 1, 30),
            usarReguaSemEncargos: false);

        // Trimestral desde 14/11/2026 renova em
        // 14/02/2027: exatos 60 dias, dentro da janela.
        var sessentaDias = await CriarContratoAsync(
            conn, vendedor, "Cliente Sessenta Dias",
            periodicidade: "trimestral",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 11, 14),
            usarReguaSemEncargos: false);

        // Trimestral desde 15/11/2026 renova em
        // 15/02/2027: 61 dias, fora da janela.
        await CriarContratoAsync(
            conn, vendedor, "Cliente Sessenta e Um Dias",
            periodicidade: "trimestral",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 11, 15),
            usarReguaSemEncargos: false);

        // Cancelado e encerrado renovariam dentro da
        // janela, mas não renovam: fora da lista.
        var cancelado = await CriarContratoAsync(
            conn, vendedor, "Cliente Cancelado",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 11, 25));
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' " +
            "WHERE id = @Id",
            new { Id = cancelado });
        var encerrado = await CriarContratoAsync(
            conn, vendedor, "Cliente Encerrado",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 11, 26));
        conn.Execute(
            "UPDATE contrato SET status = 'encerrado' " +
            "WHERE id = @Id",
            new { Id = encerrado });

        var painel = await PainelAsync(vendedor.Cliente);

        painel.QuantidadeRenovacoes.Should().Be(3);
        painel.ValorRenovacoesCentavos.Should().Be(340_000);
        painel.Renovacoes.Select(r => r.ContratoId)
            .Should().ContainInOrder(suspenso, anual, sessentaDias);

        var doSuspenso = painel.Renovacoes[0];
        doSuspenso.DataRenovacao.Should()
            .Be(new DateTime(2026, 12, 20));
        doSuspenso.DiasAteRenovacao.Should().Be(4);
        doSuspenso.Suspenso.Should().BeTrue();
        doSuspenso.DestaqueAnual.Should().BeFalse();
        doSuspenso.ValorPeriodoCentavos.Should().Be(10_000);

        var doAnual = painel.Renovacoes[1];
        doAnual.ClienteNome.Should().Be("Cliente Anual");
        doAnual.DataRenovacao.Should()
            .Be(new DateTime(2027, 1, 30));
        doAnual.DiasAteRenovacao.Should().Be(45);
        doAnual.DestaqueAnual.Should().BeTrue();
        doAnual.Suspenso.Should().BeFalse();
        doAnual.ValorPeriodoCentavos.Should().Be(300_000);

        var dosSessenta = painel.Renovacoes[2];
        dosSessenta.DataRenovacao.Should()
            .Be(new DateTime(2027, 2, 14));
        dosSessenta.DiasAteRenovacao.Should().Be(60);
        dosSessenta.DestaqueAnual.Should().BeFalse();
        dosSessenta.Suspenso.Should().BeFalse();
        dosSessenta.ValorPeriodoCentavos.Should().Be(30_000);
    }

    // T5.3.1 (isolamento) — painel de um vendedor não
    // vê coorte nem renovação do outro; flag desligada
    // não bloqueia o painel do dono.
    [Fact]
    public async Task T531_IsolamentoEFlagDesligadaNaoBloqueia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var contrato = await CriarContratoAsync(
            conn, vendedor, "Cliente Do Vendedor",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 9, 1));
        var titulo = SemearTitulo(conn, contrato,
            numero: 1, tipo: "periodo", valorCentavos: 10_000,
            vencimento: new DateTime(2026, 10, 5),
            status: "aberto");
        await BaixarAsync(vendedor.Cliente, titulo,
            new DateTime(2026, 10, 10), 10_000, quitou: true);

        var outro = SemearVendedor(conn);
        var contratoOutro = await CriarContratoAsync(
            conn, outro, "Cliente De Outro Vendedor",
            precoUnitarioCentavos: 88_000,
            dataInicio: new DateTime(2026, 11, 20));
        SemearTitulo(conn, contratoOutro,
            numero: 1, tipo: "periodo", valorCentavos: 88_000,
            vencimento: new DateTime(2026, 10, 5),
            status: "aberto");

        var painel = await PainelAsync(vendedor.Cliente);
        var outubro = Mes(painel, 2026, 10);
        outubro.ValorVencidoCentavos.Should().Be(10_000);
        outubro.ValorResolvidoCentavos.Should().Be(10_000);
        outubro.TaxaValorPercentual.Should().Be(100m);
        painel.Renovacoes.Select(r => r.ContratoId)
            .Should().NotContain(contratoOutro);

        var painelOutro = await PainelAsync(outro.Cliente);
        var outubroOutro = Mes(painelOutro, 2026, 10);
        outubroOutro.ValorVencidoCentavos.Should().Be(88_000);
        outubroOutro.ValorResolvidoCentavos.Should().Be(0);
        outubroOutro.TaxaValorPercentual.Should().Be(0m);

        // Sem controle de flag: painel continua visível
        // com modulo_financeiro_ativo=false.
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = false " +
            "WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var resultado = await Handler().HandleAsync(
            vendedor.Cliente, Referencia);
        var painelDesligado = resultado.Should().BeOfType<
            ObterTaxaRecuperacaoResult.Sucesso>().Subject.Painel;
        Mes(painelDesligado, 2026, 10).TaxaValorPercentual
            .Should().Be(100m);
    }

    private ObterTaxaRecuperacaoHandler Handler()
        => new(new ContratoRepository(Factory()));

    private async Task<TaxaRecuperacaoResult> PainelAsync(
        Guid idCliente)
    {
        var resultado = await Handler().HandleAsync(
            idCliente, Referencia);
        return resultado.Should()
            .BeOfType<ObterTaxaRecuperacaoResult.Sucesso>()
            .Subject.Painel;
    }

    private static MesTaxaRecuperacaoResult Mes(
        TaxaRecuperacaoResult painel, int ano, int mes)
        => painel.Meses.Single(
            m => m.Mes == new DateTime(ano, mes, 1));

    private async Task<Guid> CriarContratoAsync(
        NpgsqlConnection conn,
        VendedorSemeado vendedor,
        string nomeCliente,
        long precoUnitarioCentavos,
        DateTime dataInicio,
        string periodicidade = "mensal",
        bool usarReguaSemEncargos = true,
        string? modoAplicacaoEstagios = null)
    {
        var factory = Factory();
        var licencaId = SemearLicenca(conn, vendedor, nomeCliente);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new CriarContratoCommand(
                IdCliente: vendedor.Cliente,
                IdUsuario: null,
                LicencaId: licencaId,
                Tipo: "assinatura",
                Periodicidade: periodicidade,
                DataInicio: dataInicio,
                DiaVencimento: dataInicio.Day,
                PeriodoTesteDias: 0,
                TipoContagem: "usuario",
                QuantidadeContratada: 1,
                PrecoUnitarioCentavos: precoUnitarioCentavos,
                DescontoPercentual: 0,
                NumeroParcelas: null,
                ReferenciaFiscal: null,
                GerarPrimeiroTituloAutomatico: false,
                PoliticaPosQuitacao: "fim_vigencia_anterior",
                RegraAmpliacao: "proximo_titulo",
                RegraTransferencia: "transferencia_gratuita",
                PoliticaDevolucao: "proporcional",
                Regua: usarReguaSemEncargos
                    ? ReguaSemEncargos
                    : null,
                ModoAplicacaoEstagios: modoAplicacaoEstagios));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato.Id;
    }

    // Baixa pelo caminho de produção, na data escolhida:
    // a decomposição gravada é a que o handler lê para
    // achar a data em que o saldo zerou.
    private async Task BaixarAsync(
        Guid idCliente, Guid tituloId, DateTime dataBaixa,
        long valorCentavos, bool quitou)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new RegistrarBaixaCommand(
                idCliente, null, tituloId, dataBaixa,
                valorCentavos, "pix_manual", null));
        var sucesso = resultado.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        sucesso.QuitouTitulo.Should().Be(quitou);
    }

    // Título real gravado direto, para montar os status
    // e vencimentos que a coorte precisa distinguir
    // (renegociado e cancelado não nascem de um clique
    // só). O painel lê a tabela titulo de verdade.
    private static Guid SemearTitulo(
        NpgsqlConnection conn,
        Guid contratoId,
        int numero,
        string tipo,
        long valorCentavos,
        DateTime vencimento,
        string status)
    {
        var id = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo,
                   valor_centavos, vencimento, status)
              VALUES
                  (@Id, @ContratoId, @Numero, @Tipo,
                   @ValorCentavos, @Vencimento::date, @Status)",
            new
            {
                Id = id,
                ContratoId = contratoId,
                Numero = numero,
                Tipo = tipo,
                ValorCentavos = valorCentavos,
                Vencimento = vencimento,
                Status = status,
            });
        return id;
    }

    // Título do acordo ligado ao original renegociado
    // (decisão E4), com o criado_em determinístico: é
    // dele que sai a data da renegociação na coorte.
    private static void SemearAcordoRenegociacao(
        NpgsqlConnection conn,
        Guid contratoId,
        int numero,
        long valorCentavos,
        DateTime vencimento,
        Guid tituloOrigemId,
        string criadoEm)
    {
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo,
                   valor_centavos, vencimento, status,
                   titulo_origem_id, criado_em)
              VALUES
                  (@Id, @ContratoId, @Numero, 'renegociacao',
                   @ValorCentavos, @Vencimento::date, 'aberto',
                   @TituloOrigemId, @CriadoEm::timestamptz)",
            new
            {
                Id = Guid.NewGuid(),
                ContratoId = contratoId,
                Numero = numero,
                ValorCentavos = valorCentavos,
                Vencimento = vencimento,
                TituloOrigemId = tituloOrigemId,
                CriadoEm = criadoEm,
            });
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private DbConnectionFactory Factory() => new(_connectionString);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 2, @Doc, @Email, true)",
            new
            {
                Id = cliente,
                Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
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
        NpgsqlConnection conn,
        VendedorSemeado vendedor,
        string nomeCliente)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, @Nome, 2, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Nome = nomeCliente, Doc = sufixo,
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
