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
/// Baixa manual e estorno de ponta a ponta com PostgreSQL real
/// (tarefa 1.4, decisão D5, vigência derivada da seção 4.3):
///   T1.4.1 quitação estende exatamente um período, em cada
///          periodicidade recorrente;
///   T1.4.2 adiantado acumula; atrasado segue a política do
///          contrato (sugestão: fim da vigência anterior);
///   T1.4.3 parcial não estende; complementar quita e estende uma
///          vez só; acima do saldo é rejeitada;
///   T1.4.4 primeira baixa ativa após o teste; sem baixa, vigência
///          inicial é só o teste declarado (zerado = sem extras);
///   T1.4.5 estorno reabre o título e recalcula a vigência; baixa
///          original permanece imutável;
///   T1.4.6 título vencido além da suspensão suspende a
///          validação; baixa que quita reverte — inclusive
///          em conta com modulo_financeiro_ativo=false.
///   Compra única: última parcela quitada torna a licença
///   definitiva e encerra o contrato; estorno reabre.
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos demais
///   testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class BaixaFinanceiroTests : IDisposable
{
    private static readonly Guid TipoPeriodo = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Inicio = new(2026, 12, 11);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public BaixaFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_baixa_{Guid.NewGuid():N}";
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

    // T1.4.1 — Quitação estende exatamente um período em cada
    // periodicidade recorrente (início 11/12 + 7 de teste = 18/12;
    // quitando, soma os meses da periodicidade).
    [Fact]
    public async Task T141_QuitacaoEstendeUmPeriodoEmCadaPeriodicidade()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        var casos = new (string Periodicidade, DateTime FimEsperado)[]
        {
            ("mensal", new DateTime(2027, 1, 18)),
            ("trimestral", new DateTime(2027, 3, 18)),
            ("quadrimestral", new DateTime(2027, 4, 18)),
            ("semestral", new DateTime(2027, 6, 18)),
            ("anual", new DateTime(2027, 12, 18)),
        };

        foreach (var (periodicidade, fimEsperado) in casos)
        {
            var licenca = SemearLicenca(conn, vendedor);
            var contrato = await CriarContratoAsync(Comando(
                vendedor.Cliente, licenca, "assinatura", periodicidade));
            var titulo = (await TitulosDoContratoAsync(
                    vendedor.Cliente, contrato.Id))
                .Should().ContainSingle().Subject;

            var baixa = await BaixarAsync(
                vendedor.Cliente, titulo.Id, titulo.ValorCentavos,
                dataBaixa: Inicio);

            var sucesso = baixa.Should()
                .BeOfType<RegistrarBaixaResult.Sucesso>().Subject;
            sucesso.Resultado.QuitouTitulo.Should().BeTrue();
            sucesso.Resultado.Titulo.Status.Should().Be("baixado");
            sucesso.Resultado.Titulo.SaldoCentavos.Should().Be(0);
            sucesso.Resultado.VigenciaFim.Should().Be(fimEsperado);
            VigenciaFimNoBanco(conn, licenca).Should().Be(fimEsperado);
        }

        // Trilha do ciclo: baixa, quitação e vigência gravadas.
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM evento_trilha WHERE tipo_evento = 'baixa'")
            .Should().Be(5);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM evento_trilha WHERE tipo_evento = 'quitacao'")
            .Should().Be(5);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM evento_trilha WHERE tipo_evento = 'vigencia'")
            .Should().BeGreaterThanOrEqualTo(5);
    }

    // T1.4.2 — Adiantado acumula períodos; atrasado segue a
    // política gravada (sugestão: fim da vigência anterior, sem
    // empurrar o aniversário).
    [Fact]
    public async Task T142_AdiantadoAcumulaAtrasadoSeguePolitica()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        // Adiantado: gera o segundo título e quita os dois de uma
        // vez — acumula dois meses sobre 18/12.
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal"));
        await GerarProximoAsync(vendedor.Cliente, contrato.Id);
        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        foreach (var titulo in titulos)
        {
            var r = await BaixarAsync(
                vendedor.Cliente, titulo.Id, titulo.ValorCentavos,
                dataBaixa: Inicio);
            r.Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        }
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2027, 2, 18));

        // Atrasado: quitação 40 dias depois do início não empurra o
        // aniversário na política sugerida. Datas relativas ao
        // passado porque a D5 rejeita data de baixa futura —
        // simular atraso com data futura é baixa inválida, não
        // pagamento atrasado.
        var inicioPassado = DateTime.UtcNow.Date.AddDays(-40);
        var licenca2 = SemearLicenca(conn, vendedor);
        var contrato2 = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca2, "assinatura", "mensal",
            dataInicio: inicioPassado, diaVencimento: inicioPassado.Day));
        var titulo2 = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato2.Id))
            .Should().ContainSingle().Subject;
        // Quitar título atrasado é pagar o total devido com
        // encargos (tarefa 2.2, decisão E3), na data de hoje em
        // America/Sao_Paulo — a mesma referência da composição
        // exibida no título.
        var atrasada = await BaixarAsync(
            vendedor.Cliente, titulo2.Id, titulo2.TotalDevidoCentavos,
            dataBaixa: HojeSaoPaulo());
        atrasada.Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Which.Resultado.VigenciaFim
            .Should().Be(inicioPassado.AddDays(7).AddMonths(1));
    }

    // T1.4.3 — Parcial não estende; complementar quita e estende
    // uma vez só; acima do saldo é rejeitada sem gravar.
    [Fact]
    public async Task T143_ParcialNaoEstendeComplementarQuitaExcessoRejeitado()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal",
            quantidade: 2, precoUnitarioCentavos: 10_000));
        var titulo = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        titulo.ValorCentavos.Should().Be(20_000);

        // Acima do saldo: rejeitada limpo, nada gravado.
        var excesso = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 20_001, dataBaixa: Inicio);
        excesso.Should().BeOfType<RegistrarBaixaResult.Invalido>();
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM baixa WHERE titulo_id = @Id",
            new { Id = titulo.Id }).Should().Be(0);

        // Parcial: saldo cai, vigência segue só o teste (18/12).
        var parcial = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 5_000, dataBaixa: Inicio);
        var parcialOk = parcial.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject;
        parcialOk.Resultado.QuitouTitulo.Should().BeFalse();
        parcialOk.Resultado.Titulo.SaldoCentavos.Should().Be(15_000);
        parcialOk.Resultado.Titulo.Status.Should().Be("aberto");
        parcialOk.Resultado.VigenciaFim.Should().Be(new DateTime(2026, 12, 18));

        // Complementar quita e estende uma vez só (18/01).
        var complementar = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 15_000, dataBaixa: Inicio,
            forma: "transferencia");
        var complementarOk = complementar.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject;
        complementarOk.Resultado.QuitouTitulo.Should().BeTrue();
        complementarOk.Resultado.VigenciaFim.Should().Be(new DateTime(2027, 1, 18));
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2027, 1, 18));

        // Histórico: duas baixas, formas da lista fechada gravadas.
        var baixas = await BaixasDoTituloAsync(vendedor.Cliente, titulo.Id);
        baixas.Should().HaveCount(2);
        baixas.Select(b => b.FormaRecebimento)
            .Should().ContainInOrder("pix_manual", "transferencia");
        baixas.Should().OnlyContain(b => b.Origem == "manual");
    }

    // T1.4.4 — Sem baixa, vigência inicial é só o teste declarado;
    // primeira baixa ativa somando o período. Teste zerado: sem
    // dias extras. Primeiro título manual: nenhum nasce ao salvar.
    [Fact]
    public async Task T144_PrimeiraBaixaAtivaAposTeste()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);

        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal"));
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2026, 12, 18));

        var titulo = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, titulo.Id, titulo.ValorCentavos,
            dataBaixa: Inicio);
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2027, 1, 18));

        // Teste zerado + título manual: vigência inicial = início,
        // nenhum título ao salvar; gerar e baixar soma o período.
        var licenca2 = SemearLicenca(conn, vendedor);
        var contrato2 = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca2, "assinatura", "mensal",
            gerarPrimeiroTituloAutomatico: false, periodoTesteDias: 0));
        VigenciaFimNoBanco(conn, licenca2).Should().Be(Inicio);
        (await TitulosDoContratoAsync(vendedor.Cliente, contrato2.Id))
            .Should().BeEmpty();

        await GerarProximoAsync(vendedor.Cliente, contrato2.Id);
        var titulo2 = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato2.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, titulo2.Id, titulo2.ValorCentavos,
            dataBaixa: Inicio);
        VigenciaFimNoBanco(conn, licenca2).Should().Be(new DateTime(2027, 1, 11));
    }

    // T1.4.5 — Estorno de baixa que quitou reabre o título e
    // recalcula a vigência; baixa original permanece, imutável.
    [Fact]
    public async Task T145_EstornoReabreTituloERecalculaVigencia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal"));
        var titulo = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        var baixa = (await BaixarAsync(
                vendedor.Cliente, titulo.Id, titulo.ValorCentavos,
                dataBaixa: Inicio))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2027, 1, 18));

        var estorno = await EstornarAsync(
            vendedor.Cliente, baixa.Baixa.Id, "lançado em duplicidade");
        var estornoOk = estorno.Should()
            .BeOfType<EstornarBaixaResult.Sucesso>().Subject;
        estornoOk.Resultado.Titulo.Status.Should().Be("aberto");
        estornoOk.Resultado.Titulo.SaldoCentavos
            .Should().Be(titulo.ValorCentavos);
        estornoOk.Resultado.VigenciaFim.Should().Be(new DateTime(2026, 12, 18));
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2026, 12, 18));

        // Original intacta + lançamento de estorno apontando ela.
        var baixas = await BaixasDoTituloAsync(vendedor.Cliente, titulo.Id);
        baixas.Should().HaveCount(2);
        baixas[0].Tipo.Should().Be("baixa");
        baixas[0].ValorCentavos.Should().Be(titulo.ValorCentavos);
        baixas[1].Tipo.Should().Be("estorno");
        baixas[1].ValorCentavos.Should().Be(-titulo.ValorCentavos);
        baixas[1].EstornoDeId.Should().Be(baixa.Baixa.Id);
        baixas[1].Observacao.Should().Be("lançado em duplicidade");

        // Estornar de novo a mesma baixa é rejeitado.
        var deNovo = await EstornarAsync(
            vendedor.Cliente, baixa.Baixa.Id, "de novo");
        deNovo.Should().BeOfType<EstornarBaixaResult.Invalido>();

        // Imutabilidade no banco: UPDATE em baixa é bloqueado.
        var act = () => conn.Execute(
            "UPDATE baixa SET valor_centavos = 1 WHERE id = @Id",
            new { Id = baixa.Baixa.Id });
        act.Should().Throw<PostgresException>();
    }

    // T1.4.6 — Título vencido além da suspensão suspende a
    // validação; baixa que quita reverte na consulta seguinte.
    // Conta com a flag desligada idem: suspensão gravada vale.
    [Fact]
    public async Task T146_BaixaReverteSuspensaoDaValidacao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);

        // Contrato mensal começando 40 dias atrás: primeiro título
        // vence no início, régua mensal suspende com 15 dias.
        var inicioPassado = DateTime.UtcNow.Date.AddDays(-40);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "assinatura", "mensal",
            dataInicio: inicioPassado, diaVencimento: inicioPassado.Day));
        var titulo = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        // Suspensão aplicada pelo job da tarefa 5.4 (H2),
        // depois do aviso de tolerância: é a gravação que
        // suspende a validação, não o cálculo sozinho.
        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem, titulo_id)
              VALUES (@Id, 4, 'Aplicação automática (teste)',
                      'automatica', @Titulo)",
            new { Id = contrato.Id, Titulo = titulo.Id });

        var validacao = new ValidacaoLicencaRepository(
            new DbConnectionFactory(_connectionString));
        var antes = await validacao.BuscarParaValidacaoAsync(licenca);
        antes.Should().NotBeNull();
        antes.LicencaSuspensaFinanceiro.Should().BeTrue();

        // Quitação com encargos (tarefa 2.2, decisão E3): pagar
        // só o principal deixaria saldo e a suspensão de pé.
        var baixa = await BaixarAsync(
            vendedor.Cliente, titulo.Id, titulo.TotalDevidoCentavos,
            dataBaixa: HojeSaoPaulo());
        baixa.Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var depois = await validacao.BuscarParaValidacaoAsync(licenca);
        depois!.LicencaSuspensaFinanceiro.Should().BeFalse();

        // Conta com modulo_financeiro_ativo=false: a
        // suspensão gravada vale igual na validação.
        var vendedorOff = SemearVendedor(conn, moduloFinanceiroAtivo: false);
        var licencaOff = SemearLicenca(conn, vendedorOff);
        conn.Execute(
            @"INSERT INTO contrato
                  (id, id_cliente, cliente_nome, licenca_id, tipo,
                   periodicidade, quantidade_contratada,
                   valor_periodo_centavos, dia_vencimento,
                   periodo_teste_dias, status)
              VALUES (@Id, @Cliente, 'Cliente Off', @Licenca, 'assinatura',
                      'mensal', 1, 10000, 11, 7, 'ativo')",
            new
            {
                Id = Guid.NewGuid(), Cliente = vendedorOff.Cliente,
                Licenca = licencaOff,
            });
        var contratoOff = conn.QuerySingle<Guid>(
            "SELECT id FROM contrato WHERE licenca_id = @Licenca",
            new { Licenca = licencaOff });
        conn.Execute(
            @"INSERT INTO titulo
                  (contrato_id, numero, tipo, valor_centavos, vencimento, status)
              VALUES (@Contrato, 1, 'periodo', 10000, CURRENT_DATE - 40, 'aberto')",
            new { Contrato = contratoOff });
        conn.Execute(
            @"INSERT INTO configuracao_regua
                  (contrato_id, periodicidade, dias_carencia,
                   dias_ate_restrito, dias_ate_suspensao, prazo_x_dias)
              VALUES (@Contrato, 'mensal', 5, 14, 15, 15)",
            new { Contrato = contratoOff });

        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem, titulo_id)
              SELECT @Contrato, 4, 'Aplicação automática (teste)',
                     'automatica', id
              FROM titulo WHERE contrato_id = @Contrato",
            new { Contrato = contratoOff });

        var infoOff = await validacao.BuscarParaValidacaoAsync(licencaOff);
        infoOff!.LicencaSuspensaFinanceiro.Should().BeTrue();
    }

    // Compra única: parcela quitada não estende; última quitação
    // torna a licença definitiva e encerra o contrato. Estorno da
    // última parcela reabre contrato e volta à provisória.
    [Fact]
    public async Task CompraUnica_UltimaParcelaDefinitivaEEcerraContrato()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloFinanceiroAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, licenca, "compra_unica", null,
            numeroParcelas: 3));
        var parcelas = await TitulosDoContratoAsync(
            vendedor.Cliente, contrato.Id);
        parcelas.Should().HaveCount(3);

        Guid ultimaBaixa = Guid.Empty;
        foreach (var parcela in parcelas)
        {
            var r = (await BaixarAsync(
                    vendedor.Cliente, parcela.Id, parcela.ValorCentavos,
                    dataBaixa: Inicio))
                .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
                .Subject.Resultado;
            ultimaBaixa = r.Baixa.Id;
            if (parcela.Numero < 3)
            {
                // Provisória: vigência segue só o teste declarado.
                r.VigenciaFim.Should().Be(new DateTime(2026, 12, 18));
            }
            else
            {
                r.VigenciaFim.Should().Be(new DateTime(9999, 12, 31));
            }
        }

        conn.QuerySingle<string>(
            "SELECT status FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().Be("encerrado");
        VigenciaFimNoBanco(conn, licenca)
            .Should().Be(new DateTime(9999, 12, 31));

        var estorno = await EstornarAsync(
            vendedor.Cliente, ultimaBaixa, "parcela lançada errada");
        estorno.Should().BeOfType<EstornarBaixaResult.Sucesso>();
        conn.QuerySingle<string>(
            "SELECT status FROM contrato WHERE id = @Id",
            new { Id = contrato.Id }).Should().Be("ativo");
        VigenciaFimNoBanco(conn, licenca).Should().Be(new DateTime(2026, 12, 18));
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

    private static CriarContratoCommand Comando(
        Guid vendedor, Guid licenca, string tipo, string? periodicidade,
        int quantidade = 1, long precoUnitarioCentavos = 10_000,
        bool gerarPrimeiroTituloAutomatico = true,
        int? numeroParcelas = null,
        DateTime? dataInicio = null,
        int diaVencimento = 11,
        int periodoTesteDias = 7) => new(
        IdCliente: vendedor,
        IdUsuario: null,
        LicencaId: licenca,
        Tipo: tipo,
        Periodicidade: periodicidade,
        DataInicio: dataInicio ?? Inicio,
        DiaVencimento: diaVencimento,
        PeriodoTesteDias: periodoTesteDias,
        TipoContagem: "usuario",
        QuantidadeContratada: quantidade,
        PrecoUnitarioCentavos: precoUnitarioCentavos,
        DescontoPercentual: 0,
        NumeroParcelas: numeroParcelas
            ?? (tipo == "compra_unica" ? 3 : null),
        ReferenciaFiscal: null,
        GerarPrimeiroTituloAutomatico: gerarPrimeiroTituloAutomatico,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: "proximo_titulo",
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        Regua: null,
        ModoAplicacaoEstagios: "automatico");

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos,
        DateTime dataBaixa, string forma = "pix_manual")
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, dataBaixa, valorCentavos, forma, null));
    }

    private async Task<EstornarBaixaResult> EstornarAsync(
        Guid vendedor, Guid baixaId, string motivo)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new EstornarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new EstornarBaixaCommand(vendedor, null, baixaId, motivo));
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

    private async Task<IReadOnlyList<TituloResult>> TitulosDoContratoAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private async Task<IReadOnlyList<BaixaResult>> BaixasDoTituloAsync(
        Guid vendedor, Guid tituloId)
    {
        var handler = new ListarBaixasTituloHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, tituloId);
        return resultado.Should()
            .BeOfType<ListarBaixasTituloResult.Sucesso>().Subject.Baixas;
    }

    private static DateTime HojeSaoPaulo()
        => TimeZoneInfo.ConvertTime(
            DateTimeOffset.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo")).Date;

    private static DateTime VigenciaFimNoBanco(
        NpgsqlConnection conn, Guid licencaId)
        => conn.QuerySingle<DateTime>(
            "SELECT data_fim FROM licenca_periodo WHERE licenca_id = @Id",
            new { Id = licencaId });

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
