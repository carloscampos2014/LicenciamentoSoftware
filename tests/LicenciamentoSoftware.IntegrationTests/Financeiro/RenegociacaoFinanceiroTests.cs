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
/// Renegociação (spec Fase 2, tarefa 2.7, testes T2.7.1 a
/// T2.7.3, decisão E4): três formas devolvem o estágio ao
/// normal no registro, original fica renegociado nunca apagado
/// nem baixado, encargos incorporados ou perdoados fecham a
/// conta na trilha e a vigência só anda na quitação do acordo.
/// Contrato mensal de R$ 270,00 (3 × R$ 100 com 10%), início e
/// vencimento em 01/09/2026, teste declarado de 7 dias
/// (vigência inicial até 08/09). Datas fixas no passado,
/// referência injetada no handler.
/// </summary>
[Trait("Category", "Integration")]
public class RenegociacaoFinanceiroTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Inicio = new(2026, 9, 1);
    private static readonly DateTime Registro = new(2026, 9, 21);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public RenegociacaoFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_renegociacao_{Guid.NewGuid():N}";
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

    // T2.7.1 — as três formas devolvem ao estágio normal no
    // registro; original renegociado, nunca apagado, cadeia
    // original -> acordo ligada e visível na lista do contrato.
    [Theory]
    [InlineData("reagendar")]
    [InlineData("parcelamento")]
    [InlineData("juncao")]
    public async Task T271_TresFormas_EstagioNormalNoRegistro(string forma)
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        (await ReguaAsync(vendedor.Cliente, contrato.Id, Registro))
            .Estagio.Should().Be(4);

        var resultado = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, forma,
                new DateTime(2026, 10, 10), Registro,
                parcelas: forma == "parcelamento" ? 2 : null))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        resultado.EstagioCalculadoApos.Should().Be(0);
        resultado.StatusFinanceiroApos.Should().Be("a_vencer");
        resultado.TituloOriginal.Status.Should().Be("renegociado");
        resultado.TitulosAcordo.Should().OnlyContain(t =>
            t.Tipo == "renegociacao"
            && t.TituloOrigemId == titulo.Id
            && t.Status == "aberto");

        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Registro);
        regua.Estagio.Should().Be(0);
        regua.EstagioAplicado.Should().Be(0);

        // Original continua existindo, marcado; nada foi apagado.
        var titulos = await TitulosAsync(vendedor.Cliente, contrato.Id);
        titulos.Should().Contain(t =>
            t.Id == titulo.Id && t.Status == "renegociado"
            && t.SituacaoExibida == "renegociado");
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM titulo WHERE contrato_id = @Id",
            new { Id = contrato.Id })
            .Should().Be(1 + resultado.TitulosAcordo.Count);
        (await TrilhaAsync(vendedor.Cliente, contrato.Id))
            .Should().Contain(e => e.TipoEvento == "renegociacao");
    }

    // T2.7.2 — exemplo exato da E4: R$ 270,00 vencido em
    // 10/12/2026, renegociado em 30/12 com encargos de
    // R$ 7,20 (multa R$ 5,40 + juros de 20 dias R$ 1,80).
    // Incorporando: 2 × R$ 138,60 vencendo 10/01 e 10/02/2027,
    // estágio 0 em 30/12. Perdoando tudo: acordo de R$ 270,00
    // com motivo na trilha. Perdoando metade: R$ 273,60.
    [Fact]
    public async Task T272_ExemploE4_IncorporaEPerdoaFechandoConta()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var inicio = new DateTime(2026, 12, 10);
        var registro = new DateTime(2026, 12, 30);

        var incorporado = await CriarContratoMensalAsync(
            conn, vendedor, inicio);
        var titulo = (await TitulosAsync(vendedor.Cliente, incorporado.Id))
            .Should().ContainSingle().Subject;
        titulo.Vencimento.Should().Be(inicio);
        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "parcelamento",
                new DateTime(2027, 1, 10), registro, parcelas: 2))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.SaldoPrincipalCentavos.Should().Be(27_000);
        acordo.MultaCentavos.Should().Be(540);
        acordo.JurosCentavos.Should().Be(180);
        acordo.EncargosIncorporadosCentavos.Should().Be(720);
        acordo.ValorPerdoadoCentavos.Should().Be(0);
        acordo.ValorRenegociadoCentavos.Should().Be(27_720);
        acordo.TitulosAcordo.Select(t => t.ValorCentavos)
            .Should().Equal(13_860, 13_860);
        acordo.TitulosAcordo.Select(t => t.Vencimento).Should().Equal(
            new DateTime(2027, 1, 10), new DateTime(2027, 2, 10));
        (await ReguaAsync(vendedor.Cliente, incorporado.Id, registro))
            .Estagio.Should().Be(0);

        var perdoado = await CriarContratoMensalAsync(
            conn, vendedor, inicio);
        var tituloPerdao = (await TitulosAsync(
                vendedor.Cliente, perdoado.Id))
            .Should().ContainSingle().Subject;
        var acordoPerdao = (await RenegociarAsync(
                vendedor.Cliente, tituloPerdao.Id, "reagendar",
                new DateTime(2027, 1, 10), registro,
                perdaoCentavos: 720,
                motivoPerdao: "Cliente antigo, gesto comercial"))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordoPerdao.EncargosIncorporadosCentavos.Should().Be(0);
        acordoPerdao.ValorPerdoadoCentavos.Should().Be(720);
        acordoPerdao.ValorRenegociadoCentavos.Should().Be(27_000);
        acordoPerdao.TitulosAcordo.Should().ContainSingle()
            .Which.ValorCentavos.Should().Be(27_000);
        (await TrilhaAsync(vendedor.Cliente, perdoado.Id))
            .Should().Contain(e =>
                e.TipoEvento == "renegociacao"
                && e.Descricao!.Contains("perdão de R$ 7,20")
                && e.Descricao.Contains("gesto comercial"));

        var parcial = await CriarContratoMensalAsync(
            conn, vendedor, inicio);
        var tituloParcial = (await TitulosAsync(
                vendedor.Cliente, parcial.Id))
            .Should().ContainSingle().Subject;
        var acordoParcial = (await RenegociarAsync(
                vendedor.Cliente, tituloParcial.Id, "reagendar",
                new DateTime(2027, 1, 10), registro,
                perdaoCentavos: 360, motivoPerdao: "Metade dos encargos"))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordoParcial.EncargosIncorporadosCentavos.Should().Be(360);
        acordoParcial.ValorRenegociadoCentavos.Should().Be(27_360);
    }

    // T2.7.3 (reagendar) — vigência parada no registro e
    // estendida em um período só na quitação do acordo;
    // acordo vencido reentra na régua pelo vencimento dele.
    [Fact]
    public async Task T273_Reagendar_VigenciaSoNaQuitacaoDoAcordo()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var licenca = contrato.LicencaId;
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        VigenciaFim(conn, licenca).Should().Be(new DateTime(2026, 9, 8));

        // Acordo vencido reentra: 1 dia depois já é estágio 1,
        // 16 dias depois suspenso calculado.
        var tituloAcordo = acordo.TitulosAcordo
            .Should().ContainSingle().Subject;
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2026, 10, 11)))
            .Estagio.Should().Be(1);
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2026, 10, 26)))
            .Estagio.Should().Be(4);

        var baixa = (await BaixarAsync(
                vendedor.Cliente, tituloAcordo.Id, 27_720,
                new DateTime(2026, 10, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        baixa.QuitouTitulo.Should().BeTrue();
        baixa.VigenciaFim.Should().Be(new DateTime(2026, 10, 8));
        VigenciaFim(conn, licenca).Should().Be(new DateTime(2026, 10, 8));
    }

    // T2.7.3 (parcelamento) — primeira parcela quitada não
    // estende; só a última quitação do acordo estende.
    [Fact]
    public async Task T273_Parcelamento_VigenciaSoNaUltimaParcela()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "parcelamento",
                new DateTime(2026, 10, 10), Registro, parcelas: 2))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.TitulosAcordo.Should().HaveCount(2);

        var primeira = (await BaixarAsync(
                vendedor.Cliente, acordo.TitulosAcordo[0].Id, 13_860,
                new DateTime(2026, 10, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        primeira.VigenciaFim.Should().Be(new DateTime(2026, 9, 8));

        var ultima = (await BaixarAsync(
                vendedor.Cliente, acordo.TitulosAcordo[1].Id, 13_860,
                new DateTime(2026, 11, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        ultima.VigenciaFim.Should().Be(new DateTime(2026, 10, 8));
    }

    // T2.7.3 (junção) — acordo junta o atrasado ao período
    // seguinte, quitação estende os dois períodos e gerar o
    // próximo título não duplica o período juntado.
    [Fact]
    public async Task T273_Juncao_QuitarEstendeDoisPeriodosSemDuplicar()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "juncao",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.ValorRenegociadoCentavos.Should().Be(27_720);
        acordo.ValorPeriodoSeguinteCentavos.Should().Be(27_000);
        var tituloAcordo = acordo.TitulosAcordo
            .Should().ContainSingle().Subject;
        tituloAcordo.ValorCentavos.Should().Be(54_720);
        tituloAcordo.PeriodoInicio.Should().Be(Inicio);
        tituloAcordo.PeriodoFim.Should().Be(new DateTime(2026, 10, 31));
        tituloAcordo.MesesFotografados.Should().Be(2);

        var baixa = (await BaixarAsync(
                vendedor.Cliente, tituloAcordo.Id, 54_720,
                new DateTime(2026, 10, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        baixa.VigenciaFim.Should().Be(new DateTime(2026, 11, 8));

        var proximo = (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2026, 11, 1)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
        proximo.Tipo.Should().Be("periodo");
        proximo.PeriodoInicio.Should().Be(new DateTime(2026, 11, 1));
        proximo.PeriodoFim.Should().Be(new DateTime(2026, 11, 30));
    }

    // Re-renegociação: acordo vencido renegocia de novo, a
    // cadeia segue visível e a quitação final estende uma vez.
    [Fact]
    public async Task ReRenegociacao_CadeiaQuitaEEstendeUmaVez()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        var primeiroAcordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado.TitulosAcordo
            .Should().ContainSingle().Subject;

        // Acordo de R$ 277,20 vencido em 10/10, renegociado em
        // 25/10: multa R$ 5,54 + juros de 15 dias R$ 1,39.
        var segundo = (await RenegociarAsync(
                vendedor.Cliente, primeiroAcordo.Id, "reagendar",
                new DateTime(2026, 11, 10), new DateTime(2026, 10, 25)))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        segundo.EstagioCalculadoApos.Should().Be(0);
        segundo.ValorRenegociadoCentavos.Should().Be(28_413);
        var segundoAcordo = segundo.TitulosAcordo
            .Should().ContainSingle().Subject;
        segundoAcordo.TituloOrigemId.Should().Be(primeiroAcordo.Id);
        segundoAcordo.Numero.Should().Be(2);

        var titulos = await TitulosAsync(vendedor.Cliente, contrato.Id);
        titulos.Where(t => t.Status == "renegociado")
            .Select(t => t.Id)
            .Should().BeEquivalentTo([titulo.Id, primeiroAcordo.Id]);

        var baixa = (await BaixarAsync(
                vendedor.Cliente, segundoAcordo.Id, 28_413,
                new DateTime(2026, 11, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        baixa.VigenciaFim.Should().Be(new DateTime(2026, 10, 8));
    }

    // Suspenso aplicado automaticamente (H2) +
    // renegociação: aplicação encerrada na mesma
    // transação, aplicado normal, trilha.
    [Fact]
    public async Task ConfirmadoSuspenso_RenegociarEncerraConfirmacao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem, titulo_id)
              VALUES (@Id, 4, 'Aplicação automática (teste)',
                      'automatica', @Titulo)",
            new { Id = contrato.Id, Titulo = titulo.Id });
        (await ReguaAsync(vendedor.Cliente, contrato.Id, Registro))
            .EstagioAplicado.Should().Be(4);

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.ConfirmacaoEncerradaEstagio.Should().Be(4);

        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Registro);
        regua.Estagio.Should().Be(0);
        regua.EstagioAplicado.Should().Be(0);
        regua.EstagioConfirmado.Should().BeNull();
        (await TrilhaAsync(vendedor.Cliente, contrato.Id))
            .Should().Contain(e =>
                e.TipoEvento == "renegociacao"
                && e.Descricao!.Contains(
                    "Confirmação do estágio 4 encerrada"));
    }

    // A4: outro título vencido continua mandando — o resultado
    // expõe o estágio que restou em vez de fingir normal.
    [Fact]
    public async Task OutroTituloVencido_EstagioResultanteExposto()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2026, 10, 1)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>();

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 11, 10), new DateTime(2026, 10, 21)))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        // Segundo título vencido em 01/10: 20 dias, suspenso.
        acordo.EstagioCalculadoApos.Should().Be(4);
        acordo.StatusFinanceiroApos.Should().Be("suspensa");
        (await TrilhaAsync(vendedor.Cliente, contrato.Id))
            .Should().Contain(e =>
                e.TipoEvento == "renegociacao"
                && e.Descricao!.Contains("outro título vencido"));
    }

    // Compra única: parcela renegociada com acordo quitado
    // torna a licença definitiva e encerra o contrato.
    [Fact]
    public async Task CompraUnica_ParcelaRenegociadaQuitada_Definitiva()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 1);
        var contrato = await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "compra_unica",
            Periodicidade: null,
            DataInicio: Inicio,
            DiaVencimento: 1,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 1,
            PrecoUnitarioCentavos: 54_000,
            DescontoPercentual: 0,
            NumeroParcelas: 2,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null));
        var parcelas = await TitulosAsync(vendedor.Cliente, contrato.Id);
        parcelas.Should().HaveCount(2);
        (await BaixarAsync(
                vendedor.Cliente, parcelas[0].Id, 27_000, Inicio))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        // Junção não existe na compra única.
        (await RenegociarAsync(
                vendedor.Cliente, parcelas[1].Id, "juncao",
                new DateTime(2026, 11, 10), new DateTime(2026, 10, 21)))
            .Should().BeOfType<RenegociarTituloResult.Invalido>();

        var acordo = (await RenegociarAsync(
                vendedor.Cliente, parcelas[1].Id, "reagendar",
                new DateTime(2026, 11, 10), new DateTime(2026, 10, 21)))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>()
            .Subject.Resultado;
        acordo.EstagioCalculadoApos.Should().Be(0);
        var tituloAcordo = acordo.TitulosAcordo
            .Should().ContainSingle().Subject;
        tituloAcordo.ValorCentavos.Should().Be(27_720);

        var detalhe = await DetalheAsync(vendedor.Cliente, contrato.Id);
        detalhe.Status.Should().Be("ativo");
        detalhe.LicencaProvisoria.Should().BeTrue();

        var baixa = (await BaixarAsync(
                vendedor.Cliente, tituloAcordo.Id, 27_720,
                new DateTime(2026, 11, 10)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        baixa.VigenciaFim.Should().Be(new DateTime(9999, 12, 31));
        detalhe = await DetalheAsync(vendedor.Cliente, contrato.Id);
        detalhe.Status.Should().Be("encerrado");
        detalhe.LicencaProvisoria.Should().BeFalse();
        (await ReguaAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2027, 6, 1)))
            .Estagio.Should().Be(0);
    }

    // Recusas: contrato cancelado, título baixado/renegociado,
    // junção com período seguinte já gerado, flag desligada,
    // título de outro vendedor, baixa e estorno no original.
    [Fact]
    public async Task Recusas_CanceladoBaixadoJuncaoFlagEOutroVendedor()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        var semFlag = SemearVendedor(conn, moduloAtivo: false);

        // Junção com o período seguinte já gerado.
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        (await GerarProximoAsync(
                vendedor.Cliente, contrato.Id, new DateTime(2026, 10, 1)))
            .Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "juncao",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Invalido>();

        // Flag desligada e outro vendedor: nada vaza.
        (await RenegociarAsync(
                semFlag.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.ModuloInativo>();
        (await RenegociarAsync(
                outro.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.NaoEncontrado>();

        // Baixa parcial, renegociação do saldo, baixa e estorno
        // no original renegociado recusados.
        var parcial = (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 10_000, Inicio))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Sucesso>();
        (await BaixarAsync(
                vendedor.Cliente, titulo.Id, 1_000, Registro))
            .Should().BeOfType<RegistrarBaixaResult.Invalido>();
        (await EstornarAsync(
                vendedor.Cliente, parcial.Baixa.Id, "desfazer"))
            .Should().BeOfType<EstornarBaixaResult.Invalido>();
        // Original renegociado não renegocia de novo.
        (await RenegociarAsync(
                vendedor.Cliente, titulo.Id, "reagendar",
                new DateTime(2026, 11, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Invalido>();

        // Título baixado não renegocia.
        var quitado = await CriarContratoMensalAsync(conn, vendedor);
        var tituloQuitado = (await TitulosAsync(
                vendedor.Cliente, quitado.Id))
            .Should().ContainSingle().Subject;
        (await BaixarAsync(
                vendedor.Cliente, tituloQuitado.Id, 27_000, Inicio))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
        (await RenegociarAsync(
                vendedor.Cliente, tituloQuitado.Id, "reagendar",
                new DateTime(2026, 10, 10), Registro))
            .Should().BeOfType<RenegociarTituloResult.Invalido>();

        // Contrato cancelado confirmado não renegocia (E5).
        var cancelado = await CriarContratoMensalAsync(conn, vendedor);
        var tituloCancelado = (await TitulosAsync(
                vendedor.Cliente, cancelado.Id))
            .Should().ContainSingle().Subject;
        (await ConfirmarAsync(
                vendedor.Cliente, cancelado.Id, 5,
                "90 dias sem pagamento", Inicio.AddDays(90)))
            .Should().BeOfType<ConfirmarEstagioResult.Sucesso>();
        (await RenegociarAsync(
                vendedor.Cliente, tituloCancelado.Id, "reagendar",
                new DateTime(2026, 12, 10), Inicio.AddDays(90)))
            .Should().BeOfType<RenegociarTituloResult.Invalido>();
    }

    private async Task<RenegociarTituloResult> RenegociarAsync(
        Guid vendedor, Guid tituloId, string forma,
        DateTime? vencimento, DateTime referencia,
        int? parcelas = null, long perdaoCentavos = 0,
        string? motivoPerdao = null)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RenegociarTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new RenegociarTituloCommand(
                vendedor, null, tituloId, forma, vencimento,
                parcelas, perdaoCentavos, motivoPerdao),
            referencia);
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

    private async Task<ContratoDetalheResult> DetalheAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new BuscarContratoPorIdHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<BuscarContratoResult.Sucesso>().Subject.Contrato;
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

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        DateTime? inicio = null)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        var dataInicio = inicio ?? Inicio;
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: dataInicio,
            DiaVencimento: dataInicio.Day,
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
            Regua: null));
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

    private static DateTime VigenciaFim(
        NpgsqlConnection conn, Guid licencaId) =>
        conn.QuerySingle<DateTime>(
            "SELECT data_fim::timestamp FROM licenca_periodo " +
            "WHERE licenca_id = @Id",
            new { Id = licencaId });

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
