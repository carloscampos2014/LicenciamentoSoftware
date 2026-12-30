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
/// Entrega da fatura em PDF com PostgreSQL real e
/// dublê de e-mail — nunca SMTP de verdade (Fase 3,
/// tarefa 3.5, issue #294; decisões F4/F6 fechadas em
/// 14/12/2026). Cobre T3.5.1 da spec:
///
///   PDF gerado sob demanda da fotografia imutável,
///   sem arquivo guardado, com número, valores,
///   vencimento e regra declarada de multa/juros
///   (cálculo na hora do pagamento); PDF anexado ao
///   aviso automático e baixável/re-enviável pelo
///   vendedor, com trilha; nenhum endpoint público
///   (papéis provados no FinanceiroControllerTests);
///   status derivado acompanha o título em todos os
///   estados — emitida, enviada (primeiro envio
///   registrado), vencida, paga, renegociada com a
///   substituta apontada, cancelada — inclusive
///   baixa parcial com saldo restante. Desde a
///   tarefa 4.3, o espaço do Pix mostra o estado da
///   cobrança (G1/G2) em vez do "em breve".
///
/// Exemplo datado: mensal de 3 x R$ 90,00 = R$ 270,00,
/// vencimento dia 10, multa de 2% e juros de 1% ao
/// mês; a fatura de fevereiro/2025 do vendedor
/// 12345678000190 é 02/2025/12345678000190/00002.
/// Datas passadas e determinísticas, salvo o exemplo
/// de 2027 para emitida → enviada a vencer.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection.
/// </summary>
[Trait("Category", "Integration")]
public class FaturaPdfTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public FaturaPdfTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_fatura_pdf_{Guid.NewGuid():N}";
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

    // T3.5.1 — PDF da fotografia: número, emissor,
    // cliente, item, valor, vencimento e regra de
    // encargos declarada (F4), espaço do Pix reservado
    // e aviso de que não é nota fiscal. Gerado na hora,
    // sem arquivo guardado (F6): baixar de novo gera de
    // novo e grava trilha a cada download.
    [Fact]
    public async Task T351_PdfDaFotografia_BaixavelComTrilha()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        await GerarProximoAsync(
            vendedor.Cliente, contrato.Id, new DateTime(2025, 2, 10));
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Sequencia == 2);
        fatura.PrimeiroEnvioEm.Should().BeNull();

        var documento = (await BaixarPdfAsync(
                vendedor.Cliente, fatura.Id))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        documento.NomeArquivo.Should()
            .Be("fatura-02-2025-12345678000190-00002.pdf");
        documento.Conteudo.Length.Should().BeGreaterThan(1_000);
        System.Text.Encoding.ASCII
            .GetString(documento.Conteudo[..4])
            .Should().Be("%PDF");

        var textos = documento.Linhas.Select(l => l.Texto).ToList();
        textos.Should().Contain(
            "Fatura nº 02/2025/12345678000190/00002");
        textos.Should().Contain(
            "Documento de cobrança — não é nota fiscal.");
        textos.Should().Contain("Status na geração: vencida");
        textos.Should().Contain("Vendedor Teste");
        textos.Should().Contain("Documento: 12345678000190");
        textos.Should().Contain("Cliente Final Teste");
        textos.Should().Contain("Item: Aplicação Teste");
        textos.Should().Contain("3 × R$ 90,00 × 1 mês(es)");
        textos.Should().Contain("Período: 01/02/2025 a 28/02/2025");
        textos.Should().Contain("Vencimento: 10/02/2025");
        textos.Should().Contain("Valor: R$ 270,00");
        textos.Should().Contain(l =>
            l.Contains("multa de 2%", StringComparison.Ordinal)
            && l.Contains("juros de 1% ao mês", StringComparison.Ordinal)
            && l.Contains(
                "calculado na hora do pagamento",
                StringComparison.Ordinal));
        // Fase 4, tarefa 4.3 (G1): PDF gerado depois
        // do vencimento não mostra QR pagável — Pix
        // expirado, total atualizado com encargos
        // (R$ 270,00 + multa R$ 5,40 + juros de 10
        // dias R$ 0,90) e acerto manual.
        textos.Should().Contain(l =>
            l.Contains(
                "Pix expirado no vencimento (10/02/2025)",
                StringComparison.Ordinal));
        textos.Should().Contain(l =>
            l.Contains(
                "Total atualizado com encargos em " +
                "20/02/2025: R$ 276,30",
                StringComparison.Ordinal));
        textos.Should().Contain(l =>
            l.Contains(
                "Acerto manual com o emissor",
                StringComparison.Ordinal));
        textos.Should().NotContain(l =>
            l.Contains("em breve", StringComparison.Ordinal));
        documento.TemQrCodePix.Should().BeFalse();
        textos.Should().Contain(l =>
            l.Contains(
                "PDF gerado em 20/02/2025",
                StringComparison.Ordinal));

        // Baixar de novo: mesmo documento gerado na hora,
        // trilha a cada download, nenhuma fatura nova.
        (await BaixarPdfAsync(vendedor.Cliente, fatura.Id))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>();
        EventosTrilha(conn, contrato.Id, "fatura_pdf_baixado")
            .Should().Be(2);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM fatura WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(2);
    }

    // T3.5.1 — aviso automático anexa o PDF da fatura
    // vigente (F4) e o primeiro envio registrado marca
    // emitida → enviada, com o status derivado ainda
    // a_vencer (exemplo de fevereiro/2027 da spec).
    [Fact]
    public async Task T351_AvisoAnexaPdf_PrimeiroEnvioMarcaEnviada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoAsync(Comando(
            vendedor.Cliente, SemearLicenca(conn, vendedor),
            inicio: new DateTime(2027, 2, 1), diaVencimento: 10));
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        fatura.Numero.Should().Be("02/2027/12345678000190/00001");
        fatura.Status.Should().Be("a_vencer");
        fatura.PrimeiroEnvioEm.Should().BeNull();
        FaturaPdfConteudo.StatusTexto(fatura)
            .Should().Be("emitida (a vencer)");

        var falso = new EmailFalso();
        (await RodarAvisosAsync(falso, new DateTime(2027, 2, 5)))
            .Enviados.Should().Be(1);

        var email = falso.Enviados.Should().ContainSingle().Subject;
        email.CorpoHtml.Should().Contain(
            "A fatura 02/2027/12345678000190/00001 segue " +
            "anexada em PDF");
        email.CorpoHtml.Should().NotContain("http");
        var anexo = email.Anexos.Should().ContainSingle().Subject;
        anexo.NomeArquivo.Should()
            .Be("fatura-02-2027-12345678000190-00001.pdf");
        anexo.ContentType.Should().Be("application/pdf");
        System.Text.Encoding.ASCII
            .GetString(anexo.Conteudo.Span[..4])
            .Should().Be("%PDF");

        var enviada = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        enviada.Status.Should().Be("a_vencer");
        enviada.PrimeiroEnvioEm.Should().NotBeNull();
        FaturaPdfConteudo.StatusTexto(enviada)
            .Should().Be("enviada (a vencer)");
        EventosTrilha(conn, contrato.Id, "aviso_cobranca")
            .Should().Be(1);
    }

    // Título anterior à Fase 3, ainda sem fatura: o
    // aviso do marco emite a dele uma a uma, na mesma
    // transação, e anexa — nunca aviso sem PDF e nunca
    // retroativo em massa. Rodar de novo não duplica
    // e-mail, fatura nem trilha.
    [Fact]
    public async Task TituloAntigoSemFatura_AvisoEmiteEAnexaUmaVez()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        SemearTituloAntigo(
            conn, contrato.Id, numero: 2,
            periodoInicio: new DateTime(2025, 2, 1),
            vencimento: new DateTime(2025, 2, 10));
        (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle();

        var falso = new EmailFalso();
        (await RodarAvisosAsync(falso, new DateTime(2025, 2, 5)))
            .Enviados.Should().Be(1);
        (await RodarAvisosAsync(falso, new DateTime(2025, 2, 5)))
            .Enviados.Should().Be(0);

        var anexo = falso.Enviados.Should().ContainSingle().Subject
            .Anexos.Should().ContainSingle().Subject;
        anexo.NomeArquivo.Should()
            .Be("fatura-02-2025-12345678000190-00002.pdf");
        var faturas = await FaturasAsync(vendedor.Cliente);
        faturas.Should().HaveCount(2);
        faturas.Single(f => f.Sequencia == 2).PrimeiroEnvioEm
            .Should().NotBeNull();
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_emitida'
                AND ator = 'sistema'",
            new { Id = contrato.Id }).Should().Be(1);
    }

    // Reenvio manual pela tela: falha registrada na
    // trilha sem travar a próxima tentativa (o marco
    // automático não repete em loop, F7 — o manual é
    // do vendedor), sucesso com PDF anexado marca a
    // fatura como enviada e pode repetir. Opt-out
    // suprime o automático, nunca a ação manual.
    [Fact]
    public async Task ReenvioManual_FalhaSucessoOptOutERepete()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        conn.Execute(
            @"UPDATE cliente_final
              SET avisos_cobranca_opt_out = TRUE
              WHERE id = (SELECT cliente_final_id
                          FROM contrato WHERE id = @Id)",
            new { Id = contrato.Id });

        var falso = new EmailFalso { Falhar = true };
        (await ReenviarAsync(vendedor.Cliente, fatura.Id, falso))
            .Should().BeOfType<ReenviarFaturaResult.Falhou>();
        falso.Enviados.Should().BeEmpty();
        (await FaturasAsync(vendedor.Cliente))
            .Single().PrimeiroEnvioEm.Should().BeNull();

        falso.Falhar = false;
        var sucesso = (await ReenviarAsync(
                vendedor.Cliente, fatura.Id, falso))
            .Should().BeOfType<ReenviarFaturaResult.Sucesso>()
            .Subject;
        sucesso.FaturaNumero.Should().Be(fatura.Numero);
        sucesso.Destinatario.Should().Contain("@teste.local");
        var email = falso.Enviados.Should().ContainSingle().Subject;
        email.NomeRemetente.Should()
            .Be("Vendedor Teste via LicenseManager");
        email.Anexos.Should().ContainSingle()
            .Subject.NomeArquivo.Should()
            .Be("fatura-01-2025-12345678000190-00001.pdf");
        (await FaturasAsync(vendedor.Cliente))
            .Single().PrimeiroEnvioEm.Should().NotBeNull();

        // Manual pode repetir: segundo reenvio sai também.
        (await ReenviarAsync(vendedor.Cliente, fatura.Id, falso))
            .Should().BeOfType<ReenviarFaturaResult.Sucesso>();
        falso.Enviados.Should().HaveCount(2);
        EventosTrilha(conn, contrato.Id, "fatura_reenviada")
            .Should().Be(3);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_reenviada'
                AND dados_depois ->> 'Resultado' = 'falhou'",
            new { Id = contrato.Id }).Should().Be(1);
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id
                AND tipo_evento = 'fatura_reenviada'
                AND dados_depois ->> 'Resultado' = 'enviado'",
            new { Id = contrato.Id }).Should().Be(2);
    }

    // Isolamento: outro vendedor não baixa nem reenvia
    // (D7/F4); o dono, mesmo com a flag desligada, baixa
    // e reenvia normalmente.
    [Fact]
    public async Task Isolamento_FlagDesligadaNaoBloqueiaDownloadEReenvio()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        var falso = new EmailFalso();

        (await BaixarPdfAsync(outro.Cliente, fatura.Id))
            .Should().BeOfType<BaixarFaturaPdfResult.NaoEncontrada>();
        (await ReenviarAsync(outro.Cliente, fatura.Id, falso))
            .Should().BeOfType<ReenviarFaturaResult.NaoEncontrada>();

        // Sem controle de flag: o dono baixa e reenvia
        // com modulo_financeiro_ativo=false.
        conn.Execute(
            @"UPDATE cliente SET modulo_financeiro_ativo = FALSE
              WHERE id = @Id",
            new { Id = vendedor.Cliente });
        (await BaixarPdfAsync(vendedor.Cliente, fatura.Id))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>();
        (await ReenviarAsync(vendedor.Cliente, fatura.Id, falso))
            .Should().BeOfType<ReenviarFaturaResult.Sucesso>();

        falso.Enviados.Should().ContainSingle();
        EventosTrilha(conn, contrato.Id, "fatura_pdf_baixado")
            .Should().Be(1);
        EventosTrilha(conn, contrato.Id, "fatura_reenviada")
            .Should().Be(1);
    }

    // Status no PDF acompanha o título: original
    // renegociada avisa para não pagar e aponta a
    // substituta; a substituta mostra o vínculo e o
    // valor do acordo. Nunca um valor errado como
    // devido (spec 3.5).
    [Fact]
    public async Task SubstitutaEOriginal_PdfMostraVinculoEStatus()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(
            conn, moduloAtivo: true, documento: "12345678000190");
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulo = (await TitulosAsync(vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        await RenegociarAsync(
            vendedor.Cliente, titulo.Id, "reagendar",
            new DateTime(2025, 2, 20), new DateTime(2025, 1, 21));
        var faturas = await FaturasAsync(vendedor.Cliente);
        var original = faturas.Single(f => f.Sequencia == 1);
        var substituta = faturas.Single(f => f.Sequencia == 2);

        var pdfOriginal = (await BaixarPdfAsync(
                vendedor.Cliente, original.Id))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        var textosOriginal =
            pdfOriginal.Linhas.Select(l => l.Texto).ToList();
        textosOriginal.Should()
            .Contain("Status na geração: renegociada");
        textosOriginal.Should().Contain(l =>
            l.Contains("não deve ser paga", StringComparison.Ordinal)
            && l.Contains(
                "01/2025/12345678000190/00002",
                StringComparison.Ordinal));

        var pdfSubstituta = (await BaixarPdfAsync(
                vendedor.Cliente, substituta.Id))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        var textosSubstituta =
            pdfSubstituta.Linhas.Select(l => l.Texto).ToList();
        textosSubstituta.Should().Contain(
            "Fatura substituta da fatura " +
            "01/2025/12345678000190/00001.");
        textosSubstituta.Should().Contain("Valor: R$ 277,20");
        textosSubstituta.Should()
            .Contain("Vencimento: 20/02/2025");
    }

    // Baixa parcial mostra saldo restante sem fingir
    // quitação; paga e cancelada constam no PDF com o
    // status derivado do título (spec 3.5).
    [Fact]
    public async Task StatusNoPdf_ParcialPagaCancelada()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);

        var parcial = await CriarContratoMensalAsync(conn, vendedor);
        var tituloParcial = (await TitulosAsync(
                vendedor.Cliente, parcial.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, tituloParcial.Id, 10_000,
            new DateTime(2025, 1, 1));
        var faturaParcial = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == parcial.Id);
        var textosParcial = LinhasDe(faturaParcial);
        textosParcial.Should()
            .Contain("Status na geração: vencida");
        textosParcial.Should().Contain(l =>
            l.Contains(
                "Saldo restante: R$ 170,00",
                StringComparison.Ordinal)
            && l.Contains(
                "não está quitada", StringComparison.Ordinal));

        var quitado = await CriarContratoMensalAsync(conn, vendedor);
        var tituloQuitado = (await TitulosAsync(
                vendedor.Cliente, quitado.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, tituloQuitado.Id, 27_000,
            new DateTime(2025, 1, 1));
        var faturaPaga = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == quitado.Id);
        LinhasDe(faturaPaga).Should()
            .Contain("Status na geração: paga");

        var cancelado = await CriarContratoMensalAsync(conn, vendedor);
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' WHERE id = @Id",
            new { Id = cancelado.Id });
        var faturaCancelada = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == cancelado.Id);
        var textosCancelada = LinhasDe(faturaCancelada);
        textosCancelada.Should()
            .Contain("Status na geração: cancelada");
        textosCancelada.Should().Contain(l =>
            l.Contains("não deve ser paga", StringComparison.Ordinal));
    }

    // V024: trilha da entrega manual aceita os tipos
    // novos e continua recusando tipo inventado; o
    // PDF não cria tabela/coluna de arquivo nem de
    // link/token (F4/F6).
    [Fact]
    public void V024_TrilhaDaEntregaSemArquivoNemLink()
    {
        using var conn = Abrir();
        var definicao = conn.QuerySingle<string>(
            @"SELECT pg_get_constraintdef(oid)
              FROM pg_constraint
              WHERE conname = 'evento_trilha_tipo_evento_check'");
        definicao.Should().Contain("fatura_pdf_baixado");
        definicao.Should().Contain("fatura_reenviada");
        definicao.Should().Contain("fatura_emitida");

        var colunas = conn.Query<string>(
            @"SELECT column_name FROM information_schema.columns
              WHERE table_name = 'fatura'").ToList();
        colunas.Should().NotContain(c =>
            c.Contains("pdf", StringComparison.Ordinal)
            || c.Contains("arquivo", StringComparison.Ordinal)
            || c.Contains("token", StringComparison.Ordinal)
            || c.Contains("link", StringComparison.Ordinal));
    }

    private static List<string> LinhasDe(FaturaResult fatura) =>
        new PdfSharpFaturaPdfGerador()
            .Gerar(fatura, new DateTime(2025, 2, 20))
            .Linhas.Select(l => l.Texto).ToList();

    private sealed class EmailFalso : IEmailService
    {
        public List<EmailCobranca> Enviados { get; } = [];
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
                "Cobrança usa EnviarCobrancaAsync.");
        }

        public Task EnviarCobrancaAsync(
            EmailCobranca email,
            CancellationToken cancellationToken = default)
        {
            if (Falhar)
            {
                throw new InvalidOperationException(
                    "SMTP recusou o destinatário (teste).");
            }
            Enviados.Add(email);
            return Task.CompletedTask;
        }
    }

    private sealed class RelogioFalso : IClock
    {
        // 20/02/2025 15:00 UTC = 12:00 em São Paulo.
        public DateTime UtcNow { get; } =
            new(2025, 2, 20, 15, 0, 0, DateTimeKind.Utc);
    }

    private ContratoRepository Repo() =>
        new(new DbConnectionFactory(_connectionString));

    private async Task<IReadOnlyList<FaturaResult>> FaturasAsync(
        Guid vendedor)
    {
        var resultado = await new ListarFaturasHandler(Repo())
            .HandleAsync(vendedor, null, null, null, 1, 100);
        return resultado.Should()
            .BeOfType<ListarFaturasResult.Sucesso>()
            .Subject.Pagina.Itens;
    }

    private async Task<BaixarFaturaPdfResult> BaixarPdfAsync(
        Guid vendedor, Guid faturaId)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new BaixarFaturaPdfHandler(
            new ContratoRepository(factory), uow,
            new PdfSharpFaturaPdfGerador(), new RelogioFalso());
        return await handler.HandleAsync(vendedor, null, faturaId);
    }

    private async Task<ReenviarFaturaResult> ReenviarAsync(
        Guid vendedor, Guid faturaId, EmailFalso falso)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new ReenviarFaturaEmailHandler(
            new ContratoRepository(factory), uow,
            new PdfSharpFaturaPdfGerador(), falso,
            new RelogioFalso());
        return await handler.HandleAsync(vendedor, null, faturaId);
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

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var resultado = await new ListarTitulosContratoHandler(Repo())
            .HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>()
            .Subject.Titulos;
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

    private async Task<RenegociarTituloResult> RenegociarAsync(
        Guid vendedor, Guid tituloId, string forma,
        DateTime vencimento, DateTime referencia)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RenegociarTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new RenegociarTituloCommand(
                vendedor, null, tituloId, forma, vencimento,
                null, 0, null),
            referencia);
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

    private async Task<ContratoDetalheResult>
        CriarContratoMensalAsync(
            NpgsqlConnection conn, VendedorSemeado vendedor) =>
        await CriarContratoAsync(Comando(
            vendedor.Cliente, SemearLicenca(conn, vendedor)));

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        CriarContratoCommand comando)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(comando);
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
    }

    private static CriarContratoCommand Comando(
        Guid vendedor, Guid licenca,
        DateTime? inicio = null, int diaVencimento = 10) => new(
        IdCliente: vendedor,
        IdUsuario: null,
        LicencaId: licenca,
        Tipo: "assinatura",
        Periodicidade: "mensal",
        DataInicio: inicio ?? new DateTime(2025, 1, 1),
        DiaVencimento: diaVencimento,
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
        Regua: null);

    private static Guid SemearTituloAntigo(
        NpgsqlConnection conn, Guid contratoId, int numero,
        DateTime? periodoInicio, DateTime vencimento)
    {
        var titulo = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo, valor_centavos,
                   vencimento, status, periodo_inicio, periodo_fim,
                   quantidade_fotografada, preco_unitario_centavos,
                   meses_fotografados, desconto_percentual)
              VALUES (@Id, @Contrato, @Numero, 'periodo', 27000,
                      @Vencimento, 'aberto', @PeriodoInicio,
                      @PeriodoFim, 3, 9000, 1, 0)",
            new
            {
                Id = titulo, Contrato = contratoId,
                Numero = numero,
                Vencimento = vencimento.Date,
                PeriodoInicio = periodoInicio?.Date,
                PeriodoFim = periodoInicio?.Date
                    .AddMonths(1).AddDays(-1),
            });
        return titulo;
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
