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
/// Avisos automáticos de cobrança nos marcos, com
/// PostgreSQL real e dublê de e-mail — nunca SMTP de
/// verdade (Fase 3, tarefa 3.3, issue #292; decisões
/// F1/F3/F7). Cobre T3.3.1 (marcos com valor, vencimento
/// e data exata do próximo estágio; mesmo marco não
/// repete; entrar no meio do atraso sem rajada) e
/// T3.3.2 (falha e opt-out na trilha e visíveis na
/// Inadimplência; aviso de estágio restritivo tentado em
/// dia útil antes do efeito, sem adiar por falha).
///
/// Exemplo datado (datas passadas e determinísticas):
/// mensal, início e vencimento do primeiro título em
/// 10/03/2025 (segunda), 3 x R$ 100,00 com 10% =
/// R$ 270,00, carência mensal de 5 dias. Marcos:
/// 05/03 antes do vencimento, 10/03 no vencimento,
/// 11/03 vencido (R$ 270,00 + multa R$ 5,40 + juros de
/// 1 dia R$ 0,09 = R$ 275,49), 14/03 tolerância — o
/// restrito começa domingo 16/03, então o aviso prévio
/// tenta na sexta 14/03 (F7), com juros de 4 dias
/// (R$ 275,76) — e 24/03 aviso formal antes da
/// suspensão de 25/03 (juros de 14 dias, R$ 276,66).
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class AvisosCobrancaAutomaticosTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Inicio = new(2025, 3, 10);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public AvisosCobrancaAutomaticosTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_avisos_cobranca_{Guid.NewGuid():N}";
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

    // T3.3.1 — sequência completa dos marcos com valor,
    // vencimento e data exata do próximo estágio; rodar
    // o job duas vezes no mesmo marco não duplica e-mail
    // nem registro. Remetente "Vendedor via
    // LicenseManager", responder-para do vendedor, com
    // a fatura em PDF anexada desde a tarefa 3.5 (F4)
    // e sem link público.
    [Fact]
    public async Task T331_SequenciaCompletaNosMarcosSemDuplicar()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        var destinatario = EmailClienteFinal(conn, contrato.Id);
        var emailVendedor = EmailVendedor(conn, vendedor.Cliente);
        var falso = new EmailFalso();

        // Antes do marco de 5 dias: nada sai.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 4)))
            .Enviados.Should().Be(0);

        // 05/03/2025: 5 dias antes do vencimento.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 5)))
            .Enviados.Should().Be(1);
        // Idempotência: mesma data de novo é no-op.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 5)))
            .Enviados.Should().Be(0);
        falso.Enviados.Should().ContainSingle();

        // 10/03 vencimento, 11/03 vencido, 14/03
        // tolerância (véspera útil do restrito de
        // domingo 16/03) e 24/03 antes da suspensão.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 10)))
            .Enviados.Should().Be(1);
        (await RodarJobAsync(falso, new DateTime(2025, 3, 11)))
            .Enviados.Should().Be(1);
        (await RodarJobAsync(falso, new DateTime(2025, 3, 13)))
            .Enviados.Should().Be(0);
        (await RodarJobAsync(falso, new DateTime(2025, 3, 14)))
            .Enviados.Should().Be(1);
        (await RodarJobAsync(falso, new DateTime(2025, 3, 24)))
            .Enviados.Should().Be(1);
        (await RodarJobAsync(falso, new DateTime(2025, 3, 24)))
            .Enviados.Should().Be(0);

        falso.Enviados.Should().HaveCount(5);
        falso.Enviados.Should().AllSatisfy(email =>
        {
            email.Destinatario.Should().Be(destinatario);
            email.NomeRemetente.Should()
                .Be("Vendedor Teste via LicenseManager");
            email.ResponderPara.Should().Be(emailVendedor);
            // 3.5/F4: fatura completa em PDF anexado,
            // gerado na hora (F6), sem link público.
            var anexo = email.Anexos.Should()
                .ContainSingle().Subject;
            anexo.ContentType.Should().Be("application/pdf");
            anexo.NomeArquivo.Should().StartWith("fatura-")
                .And.EndWith(".pdf");
            anexo.Conteudo.Length.Should().BeGreaterThan(1_000);
            System.Text.Encoding.ASCII.GetString(
                    anexo.Conteudo.Span[..4])
                .Should().Be("%PDF");
            email.CorpoHtml.Should().Contain("anexada em PDF");
            email.CorpoHtml.Should().Contain("10/03/2025");
            email.CorpoHtml.Should().NotContain("http");
        });

        var antes = falso.Enviados[0];
        antes.Assunto.Should().Contain("10/03/2025");
        antes.CorpoHtml.Should().Contain("R$ 270,00");
        antes.CorpoHtml.Should().Contain("16/03/2025");

        var vencido = falso.Enviados[2];
        vencido.CorpoHtml.Should().Contain("R$ 270,00");
        vencido.CorpoHtml.Should().Contain("R$ 5,40");
        vencido.CorpoHtml.Should().Contain("R$ 0,09");
        vencido.CorpoHtml.Should().Contain("R$ 275,49");
        vencido.CorpoHtml.Should().Contain("16/03/2025");
        vencido.CorpoHtml.Should().Contain("25/03/2025");

        var tolerancia = falso.Enviados[3];
        tolerancia.Assunto.Should().Contain("16/03/2025");
        tolerancia.CorpoHtml.Should().Contain("R$ 275,76");

        var formal = falso.Enviados[4];
        formal.Assunto.Should().Contain("25/03/2025");
        formal.CorpoHtml.Should().Contain("R$ 276,66");
        formal.CorpoHtml.Should().Contain("suspenso em 25/03/2025");

        var avisos = Avisos(conn, contrato.Id);
        avisos.Select(a => a.Marco).Should().Equal(
            "antes_vencimento", "vencimento", "vencido",
            "tolerancia", "antes_suspensao");
        avisos.Should().AllSatisfy(aviso =>
        {
            aviso.Resultado.Should().Be("enviado");
            aviso.Destinatario.Should().Be(destinatario);
        });
        avisos.Single(a => a.Marco == "vencido")
            .ValorCentavos.Should().Be(27_549);
        avisos.Single(a => a.Marco == "tolerancia")
            .DataMarco.Should().Be("2025-03-14");
        avisos.Single(a => a.Marco == "tolerancia")
            .ProximoMarcoEm.Should().Be("2025-03-16");
        avisos.Single(a => a.Marco == "antes_suspensao")
            .ValorCentavos.Should().Be(27_666);
        EventosTrilha(conn, contrato.Id, "aviso_cobranca")
            .Should().Be(5);
    }

    // T3.3.1 (sem rajada) — entrar no regime no meio do
    // atraso só recebe o marco vigente: em tolerância
    // sai o vencido, sem antes/vencimento retroativos;
    // no restrito nada sai até a véspera útil da
    // suspensão, quando sai só o aviso formal.
    [Fact]
    public async Task T331_EntrarNoMeioDoAtrasoSemRajada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var emTolerancia = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        var emRestrito = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        var falso = new EmailFalso();

        // Primeira rodada já em 12/03/2025 para os dois:
        // só o marco vigente (vencido), um por contrato.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 12)))
            .Enviados.Should().Be(2);
        Avisos(conn, emTolerancia.Id).Should().ContainSingle()
            .Subject.Marco.Should().Be("vencido");

        // Contrato novo cuja primeira rodada é no restrito
        // (20/03): nenhum aviso retroativo; em 24/03 sai
        // só o formal antes da suspensão.
        var nasceuRestrito = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        await RodarJobAsync(falso, new DateTime(2025, 3, 20));
        Avisos(conn, nasceuRestrito.Id).Should().BeEmpty();
        await RodarJobAsync(falso, new DateTime(2025, 3, 24));
        Avisos(conn, nasceuRestrito.Id).Should().ContainSingle()
            .Subject.Marco.Should().Be("antes_suspensao");
        Avisos(conn, emRestrito.Id)
            .Select(a => a.Marco).Should().Equal(
                "vencido", "antes_suspensao");
    }

    // T3.3.2 — falha de envio registrada na trilha e
    // visível na Inadimplência, sem loop de reenvio e sem
    // adiar o efeito: em 16/03 o estágio calculado é o
    // restrito mesmo com o aviso de vencido falhado (F7).
    [Fact]
    public async Task T332_FalhaRegistradaVisivelSemAdiarSemLoop()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        var falso = new EmailFalso { Falhar = true };

        var rodada = await RodarJobAsync(
            falso, new DateTime(2025, 3, 11));
        rodada.Enviados.Should().Be(0);
        rodada.FalhasEnvio.Should().Be(1);
        falso.Tentativas.Should().Be(1);

        // Rodar de novo não tenta o mesmo marco outra vez.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 11)))
            .FalhasEnvio.Should().Be(0);
        falso.Tentativas.Should().Be(1);

        var aviso = Avisos(conn, contrato.Id)
            .Should().ContainSingle().Subject;
        aviso.Marco.Should().Be("vencido");
        aviso.Resultado.Should().Be("falhou");
        aviso.Motivo.Should().Contain("SMTP recusou");
        EventosTrilha(conn, contrato.Id, "aviso_cobranca")
            .Should().Be(1);

        var item = (await InadimplenciaAsync(
                vendedor.Cliente, new DateTime(2025, 3, 11)))
            .Should().ContainSingle().Subject;
        item.UltimoAvisoMarco.Should().Be("vencido");
        item.UltimoAvisoResultado.Should().Be("falhou");
        item.UltimoAvisoMotivo.Should().Contain("SMTP recusou");
        item.UltimoAvisoEm.Should().NotBeNull();

        // O efeito não adiou: restrito calculado em 16/03.
        var regua = await ReguaAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 3, 16));
        regua.Estagio.Should().Be(3);
    }

    // T3.3.2 — opt-out suprime com registro e aparece na
    // Inadimplência; corrigir o e-mail e remover o
    // opt-out faz o próximo marco ir para o endereço
    // corrigido. Correção e opt-out gravam trilha.
    [Fact]
    public async Task T332_OptOutSuprimeECorrecaoDeEmailValeNoProximoMarco()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        var falso = new EmailFalso();

        (await AtualizarAvisosAsync(
                vendedor.Cliente, contrato.Id, null, optOut: true))
            .Should().BeOfType<AtualizarAvisosClienteFinalResult.Sucesso>();

        var rodada = await RodarJobAsync(
            falso, new DateTime(2025, 3, 11));
        rodada.Suprimidos.Should().Be(1);
        rodada.Enviados.Should().Be(0);
        falso.Tentativas.Should().Be(0);

        var aviso = Avisos(conn, contrato.Id)
            .Should().ContainSingle().Subject;
        aviso.Resultado.Should().Be("suprimido");
        aviso.Motivo.Should().Contain("opt-out");

        var item = (await InadimplenciaAsync(
                vendedor.Cliente, new DateTime(2025, 3, 11)))
            .Should().ContainSingle().Subject;
        item.UltimoAvisoResultado.Should().Be("suprimido");
        item.AvisosOptOut.Should().BeTrue();

        (await AtualizarAvisosAsync(
                vendedor.Cliente, contrato.Id,
                "corrigido@teste.local", optOut: false))
            .Should().BeOfType<AtualizarAvisosClienteFinalResult.Sucesso>();

        // Próximo marco (tolerância, 14/03) vai para o
        // e-mail corrigido; o marco suprimido não volta.
        (await RodarJobAsync(falso, new DateTime(2025, 3, 14)))
            .Enviados.Should().Be(1);
        falso.Enviados.Should().ContainSingle()
            .Subject.Destinatario.Should()
            .Be("corrigido@teste.local");
        EventosTrilha(conn, contrato.Id, "cliente_final_avisos")
            .Should().Be(2);
    }

    // T3.3.2/F7 — suspensão numa segunda-feira: o aviso
    // formal tenta na sexta anterior, nunca no fim de
    // semana. Vencimento domingo 16/02/2025, suspensão
    // segunda 03/03/2025, aviso sexta 28/02/2025.
    [Fact]
    public async Task T332_AvisoFormalEmDiaUtilAntesDaSuspensao()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, new DateTime(2025, 2, 16),
            diaVencimento: 16);
        var falso = new EmailFalso();

        (await RodarJobAsync(falso, new DateTime(2025, 2, 28)))
            .Enviados.Should().Be(1);

        var aviso = Avisos(conn, contrato.Id)
            .Should().ContainSingle().Subject;
        aviso.Marco.Should().Be("antes_suspensao");
        aviso.DataMarco.Should().Be("2025-02-28");
        aviso.ProximoMarcoEm.Should().Be("2025-03-03");
        falso.Enviados.Should().ContainSingle()
            .Subject.CorpoHtml.Should().Contain("03/03/2025");
    }

    // F1 — vale para todo contrato do módulo, compra
    // única incluída; flag desligada não recebe aviso e
    // não corrige e-mail; contrato de outro vendedor não
    // aparece nem abre; e-mail inválido é recusado.
    [Fact]
    public async Task CompraUnicaAvisa_FlagDesligadaTambemEntra_Isolamento()
    {
        using var conn = Abrir();
        var ligado = SemearVendedor(conn, moduloAtivo: true);
        var desligado = SemearVendedor(conn, moduloAtivo: true);
        var contratoLigado = await CriarContratoMensalAsync(
            conn, ligado, Inicio, diaVencimento: 10);
        var contratoDesligado = await CriarContratoMensalAsync(
            conn, desligado, Inicio, diaVencimento: 10);
        var compraUnica = await CriarCompraUnicaAsync(conn, ligado);
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = desligado.Cliente });
        var falso = new EmailFalso();

        // Sem controle de flag: o job avisa também o
        // vendedor com modulo_financeiro_ativo=false.
        var rodada = await RodarJobAsync(
            falso, new DateTime(2025, 3, 11));
        rodada.Enviados.Should().Be(3);
        rodada.Falhas.Should().Be(0);
        Avisos(conn, contratoLigado.Id).Should().ContainSingle();
        Avisos(conn, compraUnica.Id).Should().ContainSingle();
        Avisos(conn, contratoDesligado.Id).Should().ContainSingle();

        (await AtualizarAvisosAsync(
                desligado.Cliente, contratoDesligado.Id,
                "novo@teste.local", optOut: false))
            .Should().BeOfType<
                AtualizarAvisosClienteFinalResult.Sucesso>();
        var outro = SemearVendedor(conn, moduloAtivo: true);
        (await AtualizarAvisosAsync(
                outro.Cliente, contratoLigado.Id,
                "novo@teste.local", optOut: false))
            .Should().BeOfType<
                AtualizarAvisosClienteFinalResult.NaoEncontrado>();
        (await AtualizarAvisosAsync(
                ligado.Cliente, contratoLigado.Id,
                "sem-arroba", optOut: false))
            .Should().BeOfType<
                AtualizarAvisosClienteFinalResult.Invalido>();
    }

    // V022: tabela e unicidade (título, marco, canal)
    // existem, opt-out nasce desligado, imutabilidade e
    // CHECK de tipo da trilha preservados.
    [Fact]
    public async Task V022_TabelaUnicidadeOptOutECheckPreservado()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(
            conn, vendedor, Inicio, diaVencimento: 10);
        var falso = new EmailFalso();
        (await RodarJobAsync(falso, new DateTime(2025, 3, 11)))
            .Enviados.Should().Be(1);

        conn.QuerySingle<bool>(
            @"SELECT avisos_cobranca_opt_out FROM cliente_final cf
              JOIN contrato c ON c.cliente_final_id = cf.id
              WHERE c.id = @Id",
            new { Id = contrato.Id }).Should().BeFalse();

        var duplicado = () => conn.Execute(
            @"INSERT INTO aviso_cobranca
                  (id_cliente, contrato_id, titulo_id, marco,
                   destinatario, resultado, valor_centavos,
                   vencimento, data_marco, data_referencia)
              SELECT id_cliente, contrato_id, titulo_id, marco,
                     destinatario, resultado, valor_centavos,
                     vencimento, data_marco, data_referencia
              FROM aviso_cobranca WHERE contrato_id = @Id",
            new { Id = contrato.Id });
        duplicado.Should().Throw<PostgresException>();

        var editar = () => conn.Execute(
            @"UPDATE aviso_cobranca SET resultado = 'falhou'
              WHERE contrato_id = @Id",
            new { Id = contrato.Id });
        editar.Should().Throw<PostgresException>();

        var invalido = () => conn.Execute(
            @"INSERT INTO evento_trilha
                  (contrato_id, tipo_evento, descricao, ator)
              VALUES (@Id, 'tipo_inventado', 'x', 'sistema')",
            new { Id = contrato.Id });
        invalido.Should().Throw<PostgresException>();
    }

    private sealed class EmailFalso : IEmailService
    {
        public List<EmailCobranca> Enviados { get; } = [];
        public int Tentativas { get; private set; }
        public bool Falhar { get; set; }

        public Task EnviarAsync(
            string destinatario, string assunto, string corpoHtml,
            CancellationToken cancellationToken = default)
        {
            _ = destinatario;
            _ = assunto;
            _ = corpoHtml;
            _ = cancellationToken;
            throw new NotSupportedException(
                "Aviso de cobrança usa EnviarCobrancaAsync.");
        }

        public Task EnviarCobrancaAsync(
            EmailCobranca email,
            CancellationToken cancellationToken = default)
        {
            Tentativas++;
            if (Falhar)
            {
                throw new InvalidOperationException(
                    "SMTP recusou o destinatário (teste).");
            }
            Enviados.Add(email);
            return Task.CompletedTask;
        }
    }

    private async Task<AvisosCobrancaResultado> RodarJobAsync(
        EmailFalso falso, DateTime dataReferencia,
        int tamanhoLote = 100)
    {
        var factory = new DbConnectionFactory(_connectionString);
        var servico = new AvisosCobrancaService(
            new ContratoRepository(factory),
            falso,
            new PdfSharpFaturaPdfGerador(),
            () => new UnitOfWork(factory),
            NullLogger<AvisosCobrancaService>.Instance,
            tamanhoLote);
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<IReadOnlyList<InadimplenciaItemResult>>
        InadimplenciaAsync(Guid vendedor, DateTime referencia)
    {
        var handler = new ListarInadimplenciaHandler(
            new ContratoRepository(
                new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, referencia);
        return resultado.Should()
            .BeOfType<ListarInadimplenciaResult.Sucesso>()
            .Subject.Itens;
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

    private async Task<AtualizarAvisosClienteFinalResult>
        AtualizarAvisosAsync(
            Guid vendedor, Guid contratoId, string? email, bool optOut)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new AtualizarAvisosClienteFinalHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId, email, optOut);
    }

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        DateTime inicio, int diaVencimento)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: inicio,
            DiaVencimento: diaVencimento,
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
            ModoAplicacaoEstagios: null));
    }

    private async Task<ContratoDetalheResult> CriarCompraUnicaAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 1);
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "compra_unica",
            Periodicidade: null,
            DataInicio: Inicio,
            DiaVencimento: 10,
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

    // Público porque o Dapper materializa por reflexão.
    public sealed record LinhaAviso(
        string Marco,
        string Resultado,
        string? Motivo,
        string Destinatario,
        long ValorCentavos,
        string DataMarco,
        string? ProximoMarcoEm);

    private static List<LinhaAviso> Avisos(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<LinhaAviso>(
            @"SELECT marco AS ""Marco"",
                     resultado AS ""Resultado"",
                     motivo AS ""Motivo"",
                     destinatario AS ""Destinatario"",
                     valor_centavos AS ""ValorCentavos"",
                     data_marco::text AS ""DataMarco"",
                     proximo_marco_em::text AS ""ProximoMarcoEm""
              FROM aviso_cobranca
              WHERE contrato_id = @Id
              ORDER BY data_marco, criado_em, id",
            new { Id = contratoId }).AsList();

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo",
            new { Id = contratoId, Tipo = tipo });

    private static string EmailClienteFinal(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.QuerySingle<string>(
            @"SELECT cf.email FROM cliente_final cf
              JOIN contrato c ON c.cliente_final_id = cf.id
              WHERE c.id = @Id",
            new { Id = contratoId });

    private static string EmailVendedor(
        NpgsqlConnection conn, Guid vendedorId) =>
        conn.QuerySingle<string>(
            "SELECT email FROM cliente WHERE id = @Id",
            new { Id = vendedorId });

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
