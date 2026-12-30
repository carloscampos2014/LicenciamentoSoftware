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
/// Receita prevista com PostgreSQL real (Fase 5,
/// tarefa 5.1, issue #303; decisão H1 e leituras A1 a
/// A3). Referência determinística: 16/12/2026, então o
/// horizonte é dez/2026 a nov/2027 e janeiro é o mês
/// seguinte — o exemplo fechado da H1: 10 contratos
/// mensais de R$ 100 sem título de janeiro mostram
/// previsto de janeiro R$ 1.000 e já faturado R$ 0.
/// Previsto é projeção dos contratos ativos e
/// pagantes; faturado é título real; as colunas nunca
/// se misturam e nenhum número é digitado.
/// </summary>
[Trait("Category", "Integration")]
public class ReceitaPrevistaTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Referencia =
        new(2026, 12, 16);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ReceitaPrevistaTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_receita_{Guid.NewGuid():N}";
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

    // T5.1.1 (exemplo H1) — 10 contratos mensais de
    // R$ 100, nenhum título de janeiro: previsto de
    // janeiro R$ 1.000, já faturado R$ 0. Horizonte de
    // 12 meses a partir do mês corrente (A1).
    [Fact]
    public async Task T511_ExemploH1_DezMensaisDeCemJaneiroPrevistoMilFaturadoZero()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        for (var i = 0; i < 10; i++)
        {
            await CriarContratoAsync(conn, vendedor,
                periodicidade: "mensal",
                tipoContagem: "usuario",
                quantidade: 1,
                precoUnitarioCentavos: 10_000,
                dataInicio: new DateTime(2026, 10, 10));
        }

        var painel = await PainelAsync(vendedor.Cliente);

        painel.DataReferencia.Should().Be(Referencia);
        painel.Meses.Should().HaveCount(12);
        painel.Meses[0].Mes.Should().Be(new DateTime(2026, 12, 1));
        painel.Meses[11].Mes.Should().Be(new DateTime(2027, 11, 1));

        var janeiro = Mes(painel, 2027, 1);
        janeiro.PrevistoCentavos.Should().Be(100_000);
        janeiro.FaturadoCentavos.Should().Be(0);
        var quebra = janeiro.Quebras.Should()
            .ContainSingle().Subject;
        quebra.Periodicidade.Should().Be("mensal");
        quebra.TipoContagem.Should().Be("usuario");
        quebra.PrevistoCentavos.Should().Be(100_000);
        quebra.FaturadoCentavos.Should().Be(0);
        quebra.QuantidadeRenovacoes.Should().Be(10);
        quebra.QuantidadeTitulosFaturados.Should().Be(0);

        // Todo mês do horizonte projeta os mesmos
        // R$ 1.000 — contrato mensal renova todo mês.
        painel.Meses.Should().OnlyContain(
            m => m.PrevistoCentavos == 100_000
                 && m.FaturadoCentavos == 0);
        painel.CreditoPendenteCentavos.Should().Be(0);
    }

    // T5.1.1 (faturado bate com os títulos) — com
    // títulos gerados, a coluna faturado é a soma dos
    // títulos reais do mês (aberto/baixado; cancelado
    // não faturou e renegociado conta pelos títulos do
    // acordo), e as quebras por periodicidade e tipo
    // de contagem somam os totais das duas colunas.
    [Fact]
    public async Task T511_FaturadoBateComTitulosEQuebrasSomamTotais()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);

        // Mensal por assento: 2 x R$ 50 = R$ 100/mês,
        // primeiro título já nasce (vencimento
        // 10/12/2026) — dezembro fatura R$ 100.
        var mensal = await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 2,
            precoUnitarioCentavos: 5_000,
            dataInicio: new DateTime(2026, 12, 10),
            gerarPrimeiroTitulo: true);
        // Mensal por instalação: 1 x R$ 30 = R$ 30/mês.
        var mensalInstalacao = await CriarContratoAsync(
            conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "instalacao",
            quantidade: 1,
            precoUnitarioCentavos: 3_000,
            dataInicio: new DateTime(2026, 10, 5));
        // Anual por instalação: R$ 100/mês x 12 =
        // R$ 1.200 por ano, renovando em janeiro.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "anual",
            tipoContagem: "instalacao",
            quantidade: 1,
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 1, 15));
        // Trimestral por instalação: 3 x R$ 20 x 3 =
        // R$ 180, renovando em fev/mai/ago/nov.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "trimestral",
            tipoContagem: "instalacao",
            quantidade: 3,
            precoUnitarioCentavos: 2_000,
            dataInicio: new DateTime(2026, 11, 5));
        // Semestral por assento: R$ 10 x 6 = R$ 60,
        // renovando em fev/ago.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "semestral",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 1_000,
            dataInicio: new DateTime(2026, 8, 1));
        // Quadrimestral por assento: R$ 10 x 4 = R$ 40,
        // renovando em fev/jun/out.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "quadrimestral",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 1_000,
            dataInicio: new DateTime(2026, 10, 1));

        // Títulos reais de janeiro no contrato mensal:
        // aberto R$ 100 e baixado R$ 50 faturam;
        // cancelado R$ 70 e renegociado R$ 90 não —
        // o acordo de R$ 90 fatura no lugar do
        // renegociado.
        SemearTitulo(conn, mensal, numero: 2, tipo: "periodo",
            valorCentavos: 10_000,
            vencimento: new DateTime(2027, 1, 10),
            status: "aberto");
        SemearTitulo(conn, mensal, numero: 3, tipo: "pro_rata",
            valorCentavos: 5_000,
            vencimento: new DateTime(2027, 1, 12),
            status: "baixado");
        SemearTitulo(conn, mensal, numero: 4, tipo: "pro_rata",
            valorCentavos: 7_000,
            vencimento: new DateTime(2027, 1, 13),
            status: "cancelado");
        SemearTitulo(conn, mensal, numero: 5, tipo: "periodo",
            valorCentavos: 9_000,
            vencimento: new DateTime(2027, 1, 14),
            status: "renegociado");
        SemearTitulo(conn, mensal, numero: 6,
            tipo: "renegociacao",
            valorCentavos: 9_000,
            vencimento: new DateTime(2027, 1, 20),
            status: "aberto");
        // Instalação mensal fatura R$ 30 em janeiro.
        SemearTitulo(conn, mensalInstalacao, numero: 1,
            tipo: "periodo",
            valorCentavos: 3_000,
            vencimento: new DateTime(2027, 1, 5),
            status: "aberto");

        var painel = await PainelAsync(vendedor.Cliente);

        var dezembro = Mes(painel, 2026, 12);
        dezembro.FaturadoCentavos.Should().Be(10_000);

        var janeiro = Mes(painel, 2027, 1);
        // Previsto de janeiro: mensal assento R$ 100 +
        // mensal instalação R$ 30 + anual instalação
        // R$ 1.200. Trimestral/semestral/quadrimestral
        // não renovam em janeiro.
        janeiro.PrevistoCentavos.Should().Be(133_000);
        // Faturado de janeiro bate com a soma dos
        // títulos reais do mês, conferida direto no
        // banco com a mesma regra de status.
        var somaTitulosJaneiro = conn.QuerySingle<long>(
            @"SELECT COALESCE(SUM(t.valor_centavos), 0)::bigint
              FROM titulo t
              JOIN contrato c ON c.id = t.contrato_id
              WHERE c.id_cliente = @IdCliente
                AND t.status IN ('aberto', 'baixado')
                AND t.vencimento >= DATE '2027-01-01'
                AND t.vencimento < DATE '2027-02-01'",
            new { IdCliente = vendedor.Cliente });
        somaTitulosJaneiro.Should().Be(27_000);
        janeiro.FaturadoCentavos.Should()
            .Be(somaTitulosJaneiro);

        Quebra(janeiro, "mensal", "usuario")
            .PrevistoCentavos.Should().Be(10_000);
        Quebra(janeiro, "mensal", "usuario")
            .FaturadoCentavos.Should().Be(24_000);
        Quebra(janeiro, "mensal", "instalacao")
            .PrevistoCentavos.Should().Be(3_000);
        Quebra(janeiro, "mensal", "instalacao")
            .FaturadoCentavos.Should().Be(3_000);
        Quebra(janeiro, "anual", "instalacao")
            .PrevistoCentavos.Should().Be(120_000);
        Quebra(janeiro, "anual", "instalacao")
            .FaturadoCentavos.Should().Be(0);

        // Fevereiro concentra as demais periodicidades.
        var fevereiro = Mes(painel, 2027, 2);
        Quebra(fevereiro, "trimestral", "instalacao")
            .PrevistoCentavos.Should().Be(18_000);
        Quebra(fevereiro, "semestral", "usuario")
            .PrevistoCentavos.Should().Be(6_000);
        Quebra(fevereiro, "quadrimestral", "usuario")
            .PrevistoCentavos.Should().Be(4_000);

        // Em todo mês, as quebras somam os totais das
        // duas colunas — nada some nem duplica.
        foreach (var mes in painel.Meses)
        {
            mes.Quebras.Sum(q => q.PrevistoCentavos)
                .Should().Be(mes.PrevistoCentavos);
            mes.Quebras.Sum(q => q.FaturadoCentavos)
                .Should().Be(mes.FaturadoCentavos);
        }
    }

    // T5.1.1 (quem projeta, leitura A2) — teste,
    // suspenso (estágio 4 aplicado) e cancelado ficam
    // fora do previsto; restrito (estágio 3) continua
    // projetando, porque ainda é cliente pagante.
    [Fact]
    public async Task T511_TesteSuspensoCanceladoForaRestritoDentro()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var regua = new ReguaEscolha(
            DiasCarencia: 5,
            DiasAteRestrito: 6,
            DiasAteSuspensao: 30,
            PrazoXDias: 30,
            DiasAteCancelamento: 90);

        // Pagante em dia: R$ 100/mês projeta.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 10, 10),
            regua: regua);
        // Em teste declarado (começou 14/12, 7 dias de
        // teste): R$ 200/mês não projeta.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 20_000,
            dataInicio: new DateTime(2026, 12, 14),
            periodoTesteDias: 7,
            regua: regua);
        // Suspenso: título de 10/10 aberto, 67 dias de
        // atraso em 16/12, aplicação automática do estágio
        // 4 gravada pelo job da 5.4. R$ 300/mês não projeta.
        var suspenso = await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 30_000,
            dataInicio: new DateTime(2026, 10, 10),
            gerarPrimeiroTitulo: true,
            regua: regua,
            modoAplicacaoEstagios: "automatico");
        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem)
              VALUES (@Id, 4, 'Aplicação automática (teste)',
                      'automatica')",
            new { Id = suspenso });
        // Cancelado: R$ 400/mês não projeta.
        var cancelado = await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 40_000,
            dataInicio: new DateTime(2026, 10, 10),
            regua: regua);
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' " +
            "WHERE id = @Id",
            new { Id = cancelado });
        // Restrito: título de 20/11 aberto, 26 dias de
        // atraso — estágio 3 calculado, ainda pagante.
        // R$ 500/mês projeta.
        await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 50_000,
            dataInicio: new DateTime(2026, 11, 20),
            gerarPrimeiroTitulo: true,
            regua: regua,
            modoAplicacaoEstagios: "automatico");

        var painel = await PainelAsync(vendedor.Cliente);

        var janeiro = Mes(painel, 2027, 1);
        janeiro.PrevistoCentavos.Should().Be(60_000);
        Quebra(janeiro, "mensal", "usuario")
            .QuantidadeRenovacoes.Should().Be(2);
        // Os títulos vencidos do suspenso/restrito são
        // de out/nov — fora do horizonte, janeiro não
        // fatura nada.
        janeiro.FaturadoCentavos.Should().Be(0);
    }

    // T5.1.1 (crédito fora, leitura A3; isolamento) —
    // crédito pendente aparece separado e não reduz o
    // previsto; painel de um vendedor não vê contrato
    // nem crédito do outro; flag desligada não bloqueia.
    [Fact]
    public async Task T511_CreditoForaDoPrevistoIsolamentoEFlagDesligadaNaoBloqueia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var contrato = await CriarContratoAsync(conn, vendedor,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 12, 10),
            gerarPrimeiroTitulo: true);
        // Crédito de R$ 50 com R$ 20 já aplicados:
        // restam R$ 30 pendentes no contrato (A6).
        SemearCreditoPendente(conn, vendedor.Cliente, contrato,
            valorCentavos: 5_000,
            valorAplicadoCentavos: 2_000);

        var outro = SemearVendedor(conn);
        await CriarContratoAsync(conn, outro,
            periodicidade: "mensal",
            tipoContagem: "usuario",
            quantidade: 1,
            precoUnitarioCentavos: 99_000,
            dataInicio: new DateTime(2026, 10, 10));

        var painel = await PainelAsync(vendedor.Cliente);
        Mes(painel, 2027, 1).PrevistoCentavos
            .Should().Be(10_000);
        painel.CreditoPendenteCentavos.Should().Be(3_000);

        var painelOutro = await PainelAsync(outro.Cliente);
        Mes(painelOutro, 2027, 1).PrevistoCentavos
            .Should().Be(99_000);
        painelOutro.CreditoPendenteCentavos.Should().Be(0);

        // Sem controle de flag: painel continua visível
        // com modulo_financeiro_ativo=false.
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = false " +
            "WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var resultado = await Handler().HandleAsync(
            vendedor.Cliente, Referencia);
        resultado.Should().BeOfType<
                ObterReceitaPrevistaResult.Sucesso>()
            .Which.Receita.CreditoPendenteCentavos
            .Should().Be(3_000);
    }

    private ObterReceitaPrevistaHandler Handler()
        => new(new ContratoRepository(Factory()));

    private async Task<ReceitaPrevistaResult> PainelAsync(
        Guid idCliente)
    {
        var resultado = await Handler().HandleAsync(
            idCliente, Referencia);
        return resultado.Should()
            .BeOfType<ObterReceitaPrevistaResult.Sucesso>()
            .Subject.Receita;
    }

    private static MesReceitaPrevistaResult Mes(
        ReceitaPrevistaResult painel, int ano, int mes)
        => painel.Meses.Single(
            m => m.Mes == new DateTime(ano, mes, 1));

    private static QuebraReceitaResult Quebra(
        MesReceitaPrevistaResult mes,
        string periodicidade, string tipoContagem)
        => mes.Quebras.Single(
            q => q.Periodicidade == periodicidade
                 && q.TipoContagem == tipoContagem);

    private async Task<Guid> CriarContratoAsync(
        NpgsqlConnection conn,
        VendedorSemeado vendedor,
        string periodicidade,
        string tipoContagem,
        int quantidade,
        long precoUnitarioCentavos,
        DateTime dataInicio,
        int periodoTesteDias = 0,
        bool gerarPrimeiroTitulo = false,
        ReguaEscolha? regua = null,
        string? modoAplicacaoEstagios = null)
    {
        var factory = Factory();
        var licencaId = SemearLicenca(conn, vendedor);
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
                PeriodoTesteDias: periodoTesteDias,
                TipoContagem: tipoContagem,
                QuantidadeContratada: quantidade,
                PrecoUnitarioCentavos: precoUnitarioCentavos,
                DescontoPercentual: 0,
                NumeroParcelas: null,
                ReferenciaFiscal: null,
                GerarPrimeiroTituloAutomatico: gerarPrimeiroTitulo,
                PoliticaPosQuitacao: "fim_vigencia_anterior",
                RegraAmpliacao: "proximo_titulo",
                RegraTransferencia: "transferencia_gratuita",
                PoliticaDevolucao: "proporcional",
                Regua: regua,
                ModoAplicacaoEstagios: modoAplicacaoEstagios));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato.Id;
    }

    // Título real gravado direto, para montar os
    // status que o faturado precisa distinguir
    // (cancelado/renegociado não nascem de um clique
    // só). O painel lê a tabela titulo de verdade.
    private static void SemearTitulo(
        NpgsqlConnection conn,
        Guid contratoId,
        int numero,
        string tipo,
        long valorCentavos,
        DateTime vencimento,
        string status)
    {
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo,
                   valor_centavos, vencimento, status)
              VALUES
                  (@Id, @ContratoId, @Numero, @Tipo,
                   @ValorCentavos, @Vencimento::date, @Status)",
            new
            {
                Id = Guid.NewGuid(),
                ContratoId = contratoId,
                Numero = numero,
                Tipo = tipo,
                ValorCentavos = valorCentavos,
                Vencimento = vencimento,
                Status = status,
            });
    }

    // Crédito pendente do contrato (A6 da Fase 4)
    // gravado com a fila e a cobrança que o originaram,
    // como a resolução da conciliação grava.
    private static void SemearCreditoPendente(
        NpgsqlConnection conn,
        Guid idCliente,
        Guid contratoId,
        long valorCentavos,
        long valorAplicadoCentavos)
    {
        var tituloId = conn.QuerySingle<Guid>(
            "SELECT id FROM titulo WHERE contrato_id = @Id " +
            "ORDER BY numero LIMIT 1",
            new { Id = contratoId });
        var faturaId = conn.QuerySingle<Guid>(
            "SELECT id FROM fatura WHERE titulo_id = @Id",
            new { Id = tituloId });
        var cobrancaId = Guid.NewGuid();
        var referencia = "receita-" + cobrancaId.ToString("N")[..16];
        conn.Execute(
            @"INSERT INTO cobranca_pix
                  (id, id_cliente, contrato_id, titulo_id,
                   fatura_id, ambiente, referencia, txid,
                   valor_centavos, valor_principal_centavos,
                   valor_multa_centavos, valor_juros_centavos,
                   validade_ate, estado)
              VALUES
                  (@Id, @IdCliente, @ContratoId, @TituloId,
                   @FaturaId, 'teste', @Referencia, @Referencia,
                   @Valor, @Valor, 0, 0,
                   now() + interval '1 day', 'divergente')",
            new
            {
                Id = cobrancaId,
                IdCliente = idCliente,
                ContratoId = contratoId,
                TituloId = tituloId,
                FaturaId = faturaId,
                Referencia = referencia,
                Valor = valorCentavos,
            });
        var filaId = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO fila_conciliacao
                  (id, id_cliente, cobranca_pix_id,
                   contrato_id, titulo_id, ambiente, motivo,
                   estado, valor_esperado_centavos,
                   valor_pago_centavos, resolucao)
              VALUES
                  (@Id, @IdCliente, @CobrancaId,
                   @ContratoId, @TituloId, 'teste',
                   'valor_divergente', 'resolvida',
                   @Valor, @Valor, 'credito_proximo_titulo')",
            new
            {
                Id = filaId,
                IdCliente = idCliente,
                CobrancaId = cobrancaId,
                ContratoId = contratoId,
                TituloId = tituloId,
                Valor = valorCentavos,
            });
        conn.Execute(
            @"INSERT INTO credito_contrato
                  (id, id_cliente, contrato_id,
                   fila_conciliacao_id, valor_centavos,
                   valor_aplicado_centavos, estado)
              VALUES
                  (@Id, @IdCliente, @ContratoId,
                   @FilaId, @Valor, @Aplicado, 'pendente')",
            new
            {
                Id = Guid.NewGuid(),
                IdCliente = idCliente,
                ContratoId = contratoId,
                FilaId = filaId,
                Valor = valorCentavos,
                Aplicado = valorAplicadoCentavos,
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
