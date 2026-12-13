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
/// Confirmação do vendedor nos estágios duros (spec Fase 2,
/// tarefa 2.6, testes T2.6.1 a T2.6.3, decisões E1/E2/E5/E7):
/// modo manual não suspende sem clique; confirmar grava
/// aplicado + trilha com motivo na mesma transação; automático
/// acompanha o calculado, mas o cancelamento sempre confirma;
/// reverter exige motivo e o calculado continua exibido.
/// Datas fixas no passado, referência injetada nos handlers.
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection.
/// </summary>
[Trait("Category", "Integration")]
public class ConfirmacaoEstagioTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Inicio = new(2026, 9, 1);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ConfirmacaoEstagioTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_confirmacao_{Guid.NewGuid():N}";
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

    // T2.6.1 — manual: calculado 4 sem confirmação não suspende;
    // confirmar suspende e grava trilha com motivo; baixa que
    // quita encerra a confirmação com trilha própria.
    [Fact]
    public async Task T261_ManualSemConfirmacaoNaoSuspende_ConfirmarSuspende()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        contrato.ModoAplicacaoEstagios.Should().Be("manual");

        var referencia = Inicio.AddDays(15);
        var antes = await ReguaAsync(vendedor.Cliente, contrato.Id, referencia);
        antes.Estagio.Should().Be(4);
        antes.EstagioAplicado.Should().Be(2);
        antes.StatusFinanceiroAplicado.Should().Be("tolerancia");
        antes.AguardandoConfirmacao.Should().BeTrue();

        var lista = await InadimplenciaAsync(vendedor.Cliente, referencia);
        var item = lista.Should().ContainSingle().Subject;
        item.EstagioCalculado.Should().Be(4);
        item.EstagioAplicado.Should().Be(2);
        item.AguardandoConfirmacao.Should().BeTrue();
        item.TotalDevidoCentavos.Should().BeGreaterThan(27_000);

        // Motivo é obrigatório.
        (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 4, "  ", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.Invalido>();

        var confirmada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 4,
                "Cliente não respondeu às cobranças", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>().Subject.Regua;
        confirmada.EstagioAplicado.Should().Be(4);
        confirmada.StatusFinanceiroAplicado.Should().Be("suspensa");
        confirmada.AguardandoConfirmacao.Should().BeFalse();
        confirmada.EstagioConfirmado.Should().Be(4);
        confirmada.ConfirmacaoMotivo.Should()
            .Be("Cliente não respondeu às cobranças");

        var trilha = await TrilhaAsync(vendedor.Cliente, contrato.Id);
        trilha.Should().Contain(e =>
            e.TipoEvento == "estagio_confirmado"
            && e.Descricao!.Contains("Cliente não respondeu"));

        // Quitação (R$ 270 + multa R$ 5,40 + juros de 15 dias
        // R$ 1,35) encerra a confirmação na mesma transação.
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 27_675, referencia))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var depois = await ReguaAsync(
            vendedor.Cliente, contrato.Id, referencia);
        depois.Estagio.Should().Be(0);
        depois.EstagioConfirmado.Should().BeNull();
        (await TrilhaAsync(vendedor.Cliente, contrato.Id))
            .Should().Contain(e => e.TipoEvento == "estagio_revertido_baixa");
    }

    // T2.6.2 — automático: 3/4 acompanham o calculado sem clique;
    // o 5 continua pedindo confirmação e, confirmado, cancela o
    // contrato sem reativação por baixa nem reversão.
    [Fact]
    public async Task T262_AutomaticoAcompanha_CancelamentoSempreConfirma()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: "automatico");

        var restrita = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddDays(10));
        restrita.EstagioAplicado.Should().Be(3);
        restrita.AguardandoConfirmacao.Should().BeFalse();

        var suspensa = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        suspensa.EstagioAplicado.Should().Be(4);

        // Confirmar 4 no automático é recusado: já vale sozinho.
        (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 4, "motivo",
                Inicio.AddDays(15)))
            .Should().BeOfType<ConfirmarEstagioResult.Invalido>();

        var aguardando = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddDays(90));
        aguardando.Estagio.Should().Be(5);
        aguardando.EstagioAplicado.Should().Be(4);
        aguardando.AguardandoConfirmacao.Should().BeTrue();

        var cancelada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5,
                "90 dias sem pagamento", Inicio.AddDays(90)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>().Subject.Regua;
        cancelada.StatusContrato.Should().Be("cancelado");
        cancelada.EstagioAplicado.Should().Be(5);
        cancelada.DevolucaoProporcionalCentavos.Should().Be(0);

        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 1_000, Inicio.AddDays(90)))
            .Should().BeOfType<RegistrarBaixaResult.Invalido>();
        (await ReverterAsync(
                vendedor.Cliente, contrato.Id, "desfazer",
                Inicio.AddDays(90)))
            .Should().BeOfType<ConfirmarEstagioResult.Invalido>();
        (await TrilhaAsync(vendedor.Cliente, contrato.Id))
            .Should().Contain(e =>
                e.TipoEvento == "cancelamento_inadimplencia");
    }

    // T2.6.3 — reverter confirmação exige motivo (o papel
    // Administrador é do endpoint, provado no teste de
    // controller); o calculado continua exibido aguardando.
    [Fact]
    public async Task T263_ReverterExigeMotivo_CalculadoContinuaExibido()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        var referencia = Inicio.AddDays(10);

        (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 3,
                "Restringir até regularizar", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>();

        (await ReverterAsync(
                vendedor.Cliente, contrato.Id, "", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.Invalido>();

        var revertida = (await ReverterAsync(
                vendedor.Cliente, contrato.Id,
                "Cliente prometeu pagar amanhã", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>().Subject.Regua;
        revertida.Estagio.Should().Be(3);
        revertida.EstagioAplicado.Should().Be(2);
        revertida.AguardandoConfirmacao.Should().BeTrue();
        revertida.EstagioConfirmado.Should().BeNull();

        (await TrilhaAsync(vendedor.Cliente, contrato.Id))
            .Should().Contain(e =>
                e.TipoEvento == "confirmacao_revertida"
                && e.Descricao!.Contains("prometeu pagar"));
    }

    // Cadastro (E2/E3/E5/E7): sugestões pré-selecionadas gravadas
    // quando o vendedor não escolhe; escolhas explícitas valem.
    [Fact]
    public async Task Cadastro_SugestoesPreSelecionadasEEscolhasGravadas()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);

        var sugestao = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        sugestao.ModoAplicacaoEstagios.Should().Be("manual");
        sugestao.AdiarEfeitoFimSemana.Should().BeFalse();
        sugestao.ReguaDiasAteCancelamento.Should().Be(90);
        sugestao.ReguaMultaPercentual.Should().Be(2m);
        sugestao.ReguaJurosMensalPercentual.Should().Be(1m);

        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        var escolhido = await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: Inicio,
            DiaVencimento: 1,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 3,
            PrecoUnitarioCentavos: 10_000,
            DescontoPercentual: 10m,
            NumeroParcelas: null,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: new ReguaEscolha(5, 14, 15, 15, 60, 0m, 0m),
            ModoAplicacaoEstagios: "automatico",
            AdiarEfeitoFimSemana: true));
        escolhido.ModoAplicacaoEstagios.Should().Be("automatico");
        escolhido.AdiarEfeitoFimSemana.Should().BeTrue();
        escolhido.ReguaDiasAteCancelamento.Should().Be(60);
        escolhido.ReguaMultaPercentual.Should().Be(0m);
        escolhido.ReguaJurosMensalPercentual.Should().Be(0m);
    }

    // E5: compra única de R$ 1.620,00 em 6 parcelas de R$ 270,00,
    // duas pagas; terceira vencida em 01/03/2026 e cancelamento
    // confirmado aos 90 dias (30/05/2026). Horizonte de 6 meses
    // (01/01 a 01/07 = 181 dias), uso de 149 dias, não usado de
    // 32: devolução = R$ 540,00 x 32/181 = R$ 95,47 registrados.
    [Fact]
    public async Task CancelamentoCompraUnica_DevolucaoProporcionalExata()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 1);
        var inicio = new DateTime(2026, 1, 1);
        var contrato = await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "compra_unica",
            Periodicidade: null,
            DataInicio: inicio,
            DiaVencimento: 1,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 1,
            PrecoUnitarioCentavos: 162_000,
            DescontoPercentual: 0,
            NumeroParcelas: 6,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null));

        var parcelas = await TitulosAsync(vendedor.Cliente, contrato.Id);
        parcelas.Should().HaveCount(6);
        (await BaixarAsync(vendedor.Cliente, parcelas[0].Id, 27_000, inicio))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        (await BaixarAsync(
                vendedor.Cliente, parcelas[1].Id, 27_000,
                new DateTime(2026, 2, 1)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var referencia = new DateTime(2026, 5, 30);
        var aguardando = await ReguaAsync(
            vendedor.Cliente, contrato.Id, referencia);
        aguardando.Estagio.Should().Be(5);
        aguardando.AguardandoConfirmacao.Should().BeTrue();

        var cancelada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 5,
                "Parcelas paradas há 90 dias", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>().Subject.Regua;
        cancelada.StatusContrato.Should().Be("cancelado");
        cancelada.DevolucaoProporcionalCentavos.Should().Be(9_547);

        // Dívida continua visível; baixa não reativa.
        var titulos = await TitulosAsync(vendedor.Cliente, contrato.Id);
        titulos.Where(t => t.Status == "aberto")
            .Sum(t => t.SaldoCentavos).Should().Be(108_000);
        (await BaixarAsync(
                vendedor.Cliente, parcelas[2].Id, 27_000, referencia))
            .Should().BeOfType<RegistrarBaixaResult.Invalido>();
    }

    // E7: adiamento ligado adia o efeito que cairia no sábado
    // (12/12/2026) para a segunda (14/12), sem mudar o calculado.
    [Fact]
    public async Task AdiamentoFimSemana_EfeitoSoNoProximoDiaUtil()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        var contrato = await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: new DateTime(2026, 11, 27),
            DiaVencimento: 27,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 3,
            PrecoUnitarioCentavos: 10_000,
            DescontoPercentual: 10m,
            NumeroParcelas: null,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null,
            ModoAplicacaoEstagios: "automatico",
            AdiarEfeitoFimSemana: true));

        var sabado = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2026, 12, 12));
        sabado.Estagio.Should().Be(4);
        sabado.EstagioAplicado.Should().Be(3);
        sabado.EfeitoAdiadoAte.Should().Be(new DateTime(2026, 12, 14));

        var segunda = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2026, 12, 14));
        segunda.EstagioAplicado.Should().Be(4);
        segunda.EfeitoAdiadoAte.Should().BeNull();
    }

    // Flag desligada e outro vendedor: nada vaza, nada confirma.
    [Fact]
    public async Task FlagDesligadaEOutroVendedor_NaoConfirmamNemListam()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, modo: null);
        var semFlag = SemearVendedor(conn, moduloAtivo: false);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        var referencia = Inicio.AddDays(15);

        (await ConfirmarAsync(
                semFlag.Cliente, contrato.Id, 4, "motivo", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.ModuloInativo>();
        (await ConfirmarAsync(
                outro.Cliente, contrato.Id, 4, "motivo", referencia))
            .Should().BeOfType<ConfirmarEstagioResult.NaoEncontrado>();

        var handler = new ListarInadimplenciaHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        (await handler.HandleAsync(semFlag.Cliente, referencia))
            .Should().BeOfType<ListarInadimplenciaResult.ModuloInativo>();
        var listaOutro = (await handler.HandleAsync(outro.Cliente, referencia))
            .Should().BeOfType<ListarInadimplenciaResult.Sucesso>()
            .Subject.Itens;
        listaOutro.Should().BeEmpty();
    }

    // Correção do Carlos (13/12/2026): conta nova nasce com o
    // módulo ligado e já enxerga status + sugestões da régua.
    [Fact]
    public async Task ContaNova_StatusFinanceiroAtivoComSugestoes()
    {
        using var conn = Abrir();
        var cliente = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, 'Conta Nova', 1, @Doc, @Email)",
            new { Id = cliente, Doc = sufixo, Email = $"nova{sufixo}@teste.local" });

        var handler = new ObterStatusFinanceiroHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var status = await handler.HandleAsync(cliente);
        status.ModuloAtivo.Should().BeTrue();
        status.SugestoesRegua.Should().NotBeEmpty();
        status.SugestoesRegua.Should().OnlyContain(s =>
            s.DiasAteCancelamento == 90
            && s.MultaPercentual == 2m
            && s.JurosMensalPercentual == 1m);
    }

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<IReadOnlyList<InadimplenciaItemResult>>
        InadimplenciaAsync(Guid vendedor, DateTime referencia)
    {
        var handler = new ListarInadimplenciaHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, referencia);
        return resultado.Should()
            .BeOfType<ListarInadimplenciaResult.Sucesso>().Subject.Itens;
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

    private async Task<ConfirmarEstagioResult> ReverterAsync(
        Guid vendedor, Guid contratoId, string motivo,
        DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ReverterConfirmacaoHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId, motivo, referencia);
    }

    private async Task<IReadOnlyList<EventoTrilhaResult>> TrilhaAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTrilhaContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTrilhaResult.Sucesso>().Subject.Eventos;
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos, DateTime dataBaixa)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, dataBaixa, valorCentavos,
            "pix_manual", null));
    }

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor, string? modo)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: Inicio,
            DiaVencimento: 1,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 3,
            PrecoUnitarioCentavos: 10_000,
            DescontoPercentual: 10m,
            NumeroParcelas: null,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null,
            ModoAplicacaoEstagios: modo));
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

    private static void SemearQuantidadeLicenca(
        NpgsqlConnection conn, Guid licencaId, int quantidade)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
              VALUES (@Licenca, @Quantidade)",
            new { Licenca = licencaId, Quantidade = quantidade });
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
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
