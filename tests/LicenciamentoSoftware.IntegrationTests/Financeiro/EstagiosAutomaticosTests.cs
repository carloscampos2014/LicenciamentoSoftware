using System.Data;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Estágios 3 (restrito) e 4 (suspenso) automáticos para
/// todos (Fase 5, tarefa 5.4, issue #306, teste T5.4.1;
/// decisão H2 fechada por Carlos em 16/12/2026): sem flag
/// nem interruptor do vendedor — a parte da issue que
/// pedia flag própria fica substituída pela H2 —, o job
/// das 00:55 aplica na data calculada, nunca antes do
/// aviso de tolerância tentado (tarefa 3.3), com trilha
/// do motivo; rodar de novo não duplica; pagamento
/// confirmado antes da aplicação impede o estágio e
/// quitar reverte pela leitura (E1). Cancelamento (5)
/// continua manual (H5, tarefa 5.5).
///
/// Exemplo datado (datas passadas e determinísticas):
/// mensal, início e vencimento do primeiro título em
/// 02/03/2025 (domingo), 3 x R$ 100,00 com 10% =
/// R$ 270,00, carência de 5 dias. Tolerância até 07/03,
/// restrito a partir de sábado 08/03 (aviso de tolerância
/// tentado na sexta 07/03, F7), suspenso a partir de
/// 17/03 (15 dias) e cancelamento sugerido em 31/05/2025
/// (90 dias).
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class EstagiosAutomaticosTests : IDisposable
{
    private static readonly Guid TipoPermanente =
        Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTime Inicio = new(2025, 3, 2);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly ClockMutavel _clock = new();
    private bool _disposed;

    public EstagiosAutomaticosTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_estagios_automaticos_{Guid.NewGuid():N}";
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

    // T5.4.1 — contrato no modo histórico "manual" cruza o
    // limiar do 3 e depois o do 4: estágio entra na data
    // calculada, depois do aviso de tolerância, sem
    // confirmação e sem flag; trilha gravada com motivo;
    // rodar o job de novo não duplica efeito nem trilha.
    [Fact]
    public async Task T541_RestritoESuspensoEntramNaData_SemConfirmacao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        contrato.ModoAplicacaoEstagios.Should().Be("manual");
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        titulo.Vencimento.Should().Be(Inicio);

        // Aviso de tolerância tentado na sexta 07/03/2025,
        // véspera útil do restrito de sábado (tarefa 3.3).
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));

        // 07/03: ainda tolerância (2) — nada a aplicar.
        var rodadaTolerancia = await RodarJobAsync(
            new DateTime(2025, 3, 7));
        rodadaTolerancia.Aplicados.Should().Be(0);
        rodadaTolerancia.Falhas.Should().Be(0);
        var reguaTolerancia = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 7));
        reguaTolerancia.Estagio.Should().Be(2);
        reguaTolerancia.EstagioAplicado.Should().Be(2);

        // Antes do job do dia 08/03, o calculado já é 3 mas
        // o aplicado ainda é tolerância — e não aguarda
        // clique nenhum (H2).
        var antesDoJob = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 8));
        antesDoJob.Estagio.Should().Be(3);
        antesDoJob.EstagioAplicado.Should().Be(2);
        antesDoJob.AguardandoConfirmacao.Should().BeFalse();

        // 08/03/2025: restrito entra sozinho, sem clique.
        var rodadaRestrito = await RodarJobAsync(
            new DateTime(2025, 3, 8));
        rodadaRestrito.Aplicados.Should().Be(1);
        rodadaRestrito.Falhas.Should().Be(0);
        var restrita = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 8));
        restrita.EstagioAplicado.Should().Be(3);
        restrita.StatusFinanceiroAplicado.Should().Be("restrita");
        restrita.AguardandoConfirmacao.Should().BeFalse();
        restrita.EstagioConfirmado.Should().Be(3);

        var aplicacoes = Aplicacoes(conn, contrato.Id);
        var aplicacao3 = aplicacoes.Should().ContainSingle().Subject;
        aplicacao3.Estagio.Should().Be(3);
        aplicacao3.Origem.Should().Be("automatica");
        aplicacao3.TituloId.Should().Be(titulo.Id);
        aplicacao3.Motivo.Should().Contain("6 dia(s) de atraso");
        aplicacao3.Motivo.Should().Contain("R$ 270,00");
        var trilha = TrilhaAplicacoes(conn, contrato.Id);
        trilha.Should().ContainSingle()
            .Subject.Ator.Should().Be("sistema");
        trilha.Single().Descricao.Should()
            .Contain("sem confirmação do vendedor");

        // Rodar de novo no mesmo dia: no-op, sem duplicar
        // aplicação nem trilha.
        var repetida = await RodarJobAsync(new DateTime(2025, 3, 8));
        repetida.Aplicados.Should().Be(0);
        repetida.JaAplicados.Should().Be(1);
        Aplicacoes(conn, contrato.Id).Should().ContainSingle();
        TrilhaAplicacoes(conn, contrato.Id).Should().ContainSingle();

        // Confirmar 3 à mão virou no-op de compatibilidade:
        // sucesso com a régua atual, nada gravado a mais.
        var confirmada = (await ConfirmarAsync(
                vendedor.Cliente, contrato.Id, 3,
                "clique antigo", new DateTime(2025, 3, 8)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>()
            .Subject.Regua;
        confirmada.EstagioAplicado.Should().Be(3);
        Aplicacoes(conn, contrato.Id).Should().ContainSingle();
        TrilhaAplicacoes(conn, contrato.Id).Should().ContainSingle();

        // 16/03, véspera da suspensão: continua restrito.
        (await RodarJobAsync(new DateTime(2025, 3, 16)))
            .Aplicados.Should().Be(0);
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id,
                new DateTime(2025, 3, 16)))
            .EstagioAplicado.Should().Be(3);

        // 17/03/2025, 15 dias de atraso: suspenso entra
        // sozinho e a validação nega (422 na fronteira
        // HTTP, E6) com a mensagem-padrão.
        (await RodarJobAsync(new DateTime(2025, 3, 17)))
            .Aplicados.Should().Be(1);
        var suspensa = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 17));
        suspensa.EstagioAplicado.Should().Be(4);
        suspensa.StatusFinanceiroAplicado.Should().Be("suspensa");
        Aplicacoes(conn, contrato.Id).Should().HaveCount(2);
        TrilhaAplicacoes(conn, contrato.Id).Should().HaveCount(2);

        _clock.Agora = new DateTime(2025, 3, 17, 15, 0, 0,
            DateTimeKind.Utc);
        var negada = (await HandlerLogin().HandleAsync(
                new ValidarLoginCommand(licenca, "usuario@empresa.com")))
            .Should().BeOfType<ValidarLoginResult.LicencaSuspensa>()
            .Subject;
        negada.Financeiro!.Estagio.Should().Be(4);
        negada.Financeiro.EstagioCalculado.Should().Be(4);
        negada.Financeiro.AguardandoConfirmacao.Should().BeFalse();
        negada.Financeiro.Mensagem.Should().Be("Licença suspensa.");

        // Rodar de novo já suspenso: no-op.
        var repetida4 = await RodarJobAsync(new DateTime(2025, 3, 17));
        repetida4.Aplicados.Should().Be(0);
        repetida4.JaAplicados.Should().Be(1);
        TrilhaAplicacoes(conn, contrato.Id).Should().HaveCount(2);
    }

    // T5.4.1 (guarda do aviso) — sem aviso de tolerância
    // tentado para o título que manda, o estágio não
    // entra, nem no restrito nem no suspenso; tentado o
    // aviso (mesmo com falha de e-mail, F7), o job aplica.
    [Fact]
    public async Task T541_SemAvisoTolerancia_EstagioNaoEntra()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: "automatico");
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        // 08/03 restrito calculado, nenhum aviso tentado:
        // barrado, aplicado continua tolerância.
        var barrada = await RodarJobAsync(new DateTime(2025, 3, 8));
        barrada.Aplicados.Should().Be(0);
        barrada.SemAvisoTolerancia.Should().Be(1);
        barrada.Falhas.Should().Be(0);
        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 8));
        regua.Estagio.Should().Be(3);
        regua.EstagioAplicado.Should().Be(2);
        Aplicacoes(conn, contrato.Id).Should().BeEmpty();
        TrilhaAplicacoes(conn, contrato.Id).Should().BeEmpty();

        // Nem aos 15 dias o suspenso entra sem o aviso.
        var barrada4 = await RodarJobAsync(new DateTime(2025, 3, 17));
        barrada4.Aplicados.Should().Be(0);
        barrada4.SemAvisoTolerancia.Should().Be(1);
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id,
                new DateTime(2025, 3, 17)))
            .EstagioAplicado.Should().Be(2);

        // Aviso tentado com falha de e-mail conta (F7: um
        // e-mail errado não vira imunidade) — o job aplica
        // direto o estágio vigente, sem rajada do 3.
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "falhou",
            dataMarco: new DateTime(2025, 3, 7));
        (await RodarJobAsync(new DateTime(2025, 3, 17)))
            .Aplicados.Should().Be(1);
        var suspensa = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 17));
        suspensa.EstagioAplicado.Should().Be(4);
        Aplicacoes(conn, contrato.Id).Should().ContainSingle()
            .Subject.Estagio.Should().Be(4);
        TrilhaAplicacoes(conn, contrato.Id).Should().ContainSingle();
    }

    // T5.4.1 (pagamento antes / quitação reverte) —
    // pagamento confirmado e baixado antes da aplicação
    // impede o estágio; depois de suspenso, quitar reverte
    // pela leitura e encerra a aplicação automática.
    [Fact]
    public async Task T541_PagamentoAntesImpede_QuitarReverte()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);

        // Contrato A: baixa total em 10/03 (8 dias, já
        // restrito calculado) antes de o job rodar nesse
        // dia — o job confere o atraso na hora e não aplica.
        var licencaA = SemearLicenca(conn, vendedor);
        var contratoA = await CriarContratoMensalAsync(
            conn, vendedor, licencaA, modo: null);
        var tituloA = (await TitulosAsync(
                vendedor.Cliente, contratoA.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contratoA.Id, tituloA.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));
        // R$ 270,00 + multa de 2% (R$ 5,40) + juros de
        // 8 dias a 1% a.m. (R$ 0,72).
        (await BaixarAsync(
                vendedor.Cliente, tituloA.Id, 27_612,
                new DateTime(2025, 3, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        var rodadaA = await RodarJobAsync(new DateTime(2025, 3, 10));
        rodadaA.Aplicados.Should().Be(0);
        rodadaA.Falhas.Should().Be(0);
        var reguaA = await ReguaAsync(
            vendedor.Cliente, contratoA.Id, new DateTime(2025, 3, 10));
        reguaA.Estagio.Should().Be(0);
        reguaA.EstagioAplicado.Should().Be(0);
        Aplicacoes(conn, contratoA.Id).Should().BeEmpty();

        // Contrato B: suspenso pelo job em 17/03; quitar
        // reverte na leitura seguinte, sem segundo caminho.
        var licencaB = SemearLicenca(conn, vendedor);
        var contratoB = await CriarContratoMensalAsync(
            conn, vendedor, licencaB, modo: null);
        var tituloB = (await TitulosAsync(
                vendedor.Cliente, contratoB.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contratoB.Id, tituloB.Id,
            marco: "tolerancia", resultado: "suprimido",
            dataMarco: new DateTime(2025, 3, 7));
        (await RodarJobAsync(new DateTime(2025, 3, 17)))
            .Aplicados.Should().Be(1);
        (await ReguaAsync(
                vendedor.Cliente, contratoB.Id,
                new DateTime(2025, 3, 17)))
            .EstagioAplicado.Should().Be(4);

        // R$ 270,00 + multa de 2% (R$ 5,40) + juros de
        // 15 dias a 1% a.m. (R$ 1,35).
        (await BaixarAsync(
                vendedor.Cliente, tituloB.Id, 27_675,
                new DateTime(2025, 3, 17)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        var revertida = await ReguaAsync(
            vendedor.Cliente, contratoB.Id, new DateTime(2025, 3, 17));
        revertida.Estagio.Should().Be(0);
        revertida.EstagioAplicado.Should().Be(0);
        revertida.EstagioConfirmado.Should().BeNull();

        // Job depois da quitação não reaplica nada.
        (await RodarJobAsync(new DateTime(2025, 3, 18)))
            .Aplicados.Should().Be(0);
        TrilhaAplicacoes(conn, contratoB.Id).Should().ContainSingle();
    }

    // T5.4.1 (cancelamento nunca automático) — além dos
    // 90 dias, o job mantém no máximo o suspenso e o
    // contrato segue sugerido, não cancelado (H5; a
    // prova completa é a tarefa 5.5).
    [Fact]
    public async Task T541_AlemDe90Dias_ContinuaSuspensoNaoCancelado()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));

        (await RodarJobAsync(new DateTime(2025, 5, 31)))
            .Aplicados.Should().Be(1);
        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 5, 31));
        regua.Estagio.Should().Be(5);
        regua.EstagioAplicado.Should().Be(4);
        regua.StatusContrato.Should().NotBe("cancelado");
        regua.AguardandoConfirmacao.Should().BeTrue();
        Aplicacoes(conn, contrato.Id).Should().ContainSingle()
            .Subject.Estagio.Should().Be(4);
    }

    // Isolamento: vendedor com a flag desligada entra na
    // varredura igual (sem controle de flag) e o job de um
    // vendedor não aplica estágio no contrato do outro —
    // cada contrato é lido tenant-scoped.
    [Fact]
    public async Task FlagDesligadaTambemEntra_IsolamentoEntreVendedores()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, licenca, modo: null);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, vendedor, contrato.Id, titulo.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));

        var semModulo = SemearVendedor(conn, moduloAtivo: true);
        var licencaSem = SemearLicenca(conn, semModulo);
        var contratoSem = await CriarContratoMensalAsync(
            conn, semModulo, licencaSem, modo: null);
        var tituloSem = (await TitulosAsync(
                semModulo.Cliente, contratoSem.Id))
            .Should().ContainSingle().Subject;
        SemearAviso(conn, semModulo, contratoSem.Id, tituloSem.Id,
            marco: "tolerancia", resultado: "enviado",
            dataMarco: new DateTime(2025, 3, 7));
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = FALSE " +
            "WHERE id = @Id",
            new { Id = semModulo.Cliente });

        // Sem controle de flag: o job aplica também no
        // vendedor com modulo_financeiro_ativo=false.
        var rodada = await RodarJobAsync(new DateTime(2025, 3, 17));
        rodada.Aplicados.Should().Be(2);
        rodada.Falhas.Should().Be(0);
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id,
                new DateTime(2025, 3, 17)))
            .EstagioAplicado.Should().Be(4);
        (await ReguaAsync(
                semModulo.Cliente, contratoSem.Id,
                new DateTime(2025, 3, 17)))
            .EstagioAplicado.Should().Be(4);
        Aplicacoes(conn, contratoSem.Id).Should().ContainSingle();
        TrilhaAplicacoes(conn, contratoSem.Id).Should().ContainSingle();

        // Outro vendedor não enxerga nem confirma o
        // contrato alheio.
        var outro = SemearVendedor(conn, moduloAtivo: true);
        (await ConfirmarAsync(
                outro.Cliente, contrato.Id, 4, "motivo",
                new DateTime(2025, 3, 17)))
            .Should().BeOfType<ConfirmarEstagioResult.NaoEncontrado>();
    }

    private async Task<AplicacaoEstagiosAutomaticosResultado>
        RodarJobAsync(DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AplicacaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<AplicacaoEstagiosAutomaticosService>.Instance);
        return await servico.ExecutarAsync(referencia);
    }

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>()
            .Subject.Titulos;
    }

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos,
        DateTime dataBaixa)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, dataBaixa, valorCentavos,
            "pix_manual", null));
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

    private ValidarLoginHandler HandlerLogin() => new(
        new ValidacaoLicencaRepository(
            new DbConnectionFactory(_connectionString)),
        new SessaoRepoNaoUsado(),
        new LogRepoNaoUsado(),
        new UnitOfWorkNaoUsado(),
        _clock,
        NullLogger<ValidarLoginHandler>.Instance);

    private sealed record AplicacaoGravada(
        int Estagio, string Origem, Guid? TituloId, string Motivo);

    private static List<AplicacaoGravada> Aplicacoes(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<AplicacaoGravada>(
            @"SELECT estagio AS Estagio, origem AS Origem,
                     titulo_id AS TituloId, motivo AS Motivo
              FROM confirmacao_estagio
              WHERE contrato_id = @Contrato
              ORDER BY confirmado_em, id",
            new { Contrato = contratoId }).AsList();

    private sealed record EventoAplicacao(string Ator, string Descricao);

    private static List<EventoAplicacao> TrilhaAplicacoes(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<EventoAplicacao>(
            @"SELECT ator AS Ator, descricao AS Descricao
              FROM evento_trilha
              WHERE contrato_id = @Contrato
                AND tipo_evento = 'estagio_aplicado_automatico'
              ORDER BY criado_em, id",
            new { Contrato = contratoId }).AsList();

    private static void SemearAviso(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid contratoId, Guid tituloId, string marco,
        string resultado, DateTime dataMarco)
    {
        conn.Execute(
            @"INSERT INTO aviso_cobranca
                  (id_cliente, contrato_id, titulo_id, marco,
                   canal, destinatario, resultado, motivo,
                   valor_centavos, vencimento, data_marco,
                   data_referencia, proximo_estagio,
                   proximo_marco_em)
              VALUES
                  (@Cliente, @Contrato, @Titulo, @Marco,
                   'email', 'final@teste.local', @Resultado,
                   @Motivo, 27000, @Vencimento, @DataMarco,
                   @DataMarco, 3, @ProximoMarco)",
            new
            {
                Cliente = vendedor.Cliente,
                Contrato = contratoId,
                Titulo = tituloId,
                Marco = marco,
                Resultado = resultado,
                Motivo = resultado == "enviado"
                    ? null
                    : "motivo registrado do aviso",
                Vencimento = Inicio,
                DataMarco = dataMarco,
                ProximoMarco = new DateTime(2025, 3, 8),
            });
    }

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid licenca, string? modo)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios
                  (licenca_id, quantidade_maxima)
              VALUES (@Licenca, 3)",
            new { Licenca = licenca });

        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new CriarContratoCommand(
                IdCliente: vendedor.Cliente,
                IdUsuario: null,
                LicencaId: licenca,
                Tipo: "assinatura",
                Periodicidade: "mensal",
                DataInicio: Inicio,
                DiaVencimento: 2,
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
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;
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
            @"INSERT INTO cliente
                  (id, razao_social, tipo_inscricao,
                   numero_inscricao, email,
                   modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
            });
        conn.Execute(
            @"INSERT INTO cliente_final
                  (id, id_cliente, razao_social, tipo_inscricao,
                   numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1,
                      @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO aplicacao
                  (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPermanente });

        return new VendedorSemeado(cliente, clienteFinal, aplicacao);
    }

    private static Guid SemearLicenca(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final
                  (id, id_cliente, razao_social, tipo_inscricao,
                   numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1,
                      @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });

        var licenca = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO licenca
                  (id, id_cliente, id_cliente_final, id_aplicativo)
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

    // Relógio injetável: a data de referência da régua é o
    // "hoje" em America/Sao_Paulo derivado daqui (E7);
    // 15h UTC cai no mesmo dia civil em São Paulo.
    private sealed class ClockMutavel : IClock
    {
        public DateTime Agora { get; set; } =
            new(2025, 3, 2, 15, 0, 0, DateTimeKind.Utc);

        public DateTime UtcNow => Agora;
    }

    // Stubs: licença permanente não usa sessão/UoW no
    // login; o log de validação é fire-and-forget e não é
    // o objeto destes testes.
    private sealed class LogRepoNaoUsado : IValidacaoLogRepository
    {
        public Task InserirAsync(
            Guid idLicenca, string tipoOperacao, string resultado,
            string? motivoErro = null, string? ipOrigem = null,
            CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class SessaoRepoNaoUsado : ILicencaSessaoRepository
    {
        public Task<SessaoResult?> BuscarPorIdAsync(
            Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessaoResult>> ListarPorLicencaAsync(
            Guid idLicenca, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task EncerrarAsync(
            Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ContarUsuariosDistintosAtivosPorLicencaAsync(
            Guid idLicenca, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ContarAtivasPorUsuarioAsync(
            Guid idLicenca, string identificadorUsuario,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task InserirAsync(
            Domain.Entities.LicencaSessao sessao,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task AtualizarAtividadeAsync(
            Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> EncerrarSessoesInativasAsync(
            DateTime limiteAtividade, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnitOfWorkNaoUsado : IUnitOfWork
    {
        public IDbConnection Connection =>
            throw new NotSupportedException();
        public IDbTransaction Transaction =>
            throw new NotSupportedException();
        public Task BeginAsync(
            IsolationLevel isolationLevel =
                IsolationLevel.ReadCommitted,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task CommitAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task RollbackAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
