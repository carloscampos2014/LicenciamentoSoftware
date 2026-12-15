using System.Globalization;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Uma linha do desenho da fatura em PDF (Fase 3,
/// tarefa 3.5, decisões F4/F6): texto já formatado em
/// pt-BR, tamanho e peso. O modelo de linhas é a
/// fotografia que vai para o papel — o teste afirma
/// sobre ele, sem depender de extrair texto do PDF.
/// </summary>
public sealed record FaturaPdfLinha(
    string Texto,
    double Tamanho = 10.5,
    bool Negrito = false,
    double EspacoAntes = 0);

/// <summary>
/// PDF da fatura gerado sob demanda (decisão F6): nome
/// do arquivo, bytes e as linhas desenhadas. Nenhum
/// arquivo é guardado — cada anexo/download gera de
/// novo a partir da fotografia imutável da fatura.
/// </summary>
public sealed record FaturaPdfDocumento(
    string NomeArquivo,
    byte[] Conteudo,
    IReadOnlyList<FaturaPdfLinha> Linhas,
    // True só quando o PDF desenhou a imagem do QR
    // pagável (Fase 4, tarefa 4.3): o teste afirma
    // sobre ele sem extrair imagem do PDF.
    bool TemQrCodePix = false);

/// <summary>
/// Estado do Pix da fatura no momento da geração do
/// PDF (Fase 4, tarefa 4.3, decisões G1/G2): pagável
/// com copia-e-cola e validade até o vencimento;
/// expirado no vencimento, com o total atualizado
/// com encargos e acerto manual; cancelado/não
/// pagável (título pago, cancelado ou renegociado);
/// ou indisponível (sem credencial ativa ou provedor
/// falhou — fatura e aviso saem sem Pix, G2). Quem
/// monta é o CobrancaPixService, já sincronizado com
/// o título; o PDF nunca mostra QR morto como se
/// fosse pagável.
/// </summary>
public sealed record FaturaPdfPix(
    string Estado,
    string? CopiaECola = null,
    long? ValorCentavos = null,
    DateTime? ValidadeAte = null,
    long? TotalAtualizadoCentavos = null,
    string? Ambiente = null);

/// <summary>
/// Porta de geração do PDF da fatura. A implementação
/// (Infrastructure) usa biblioteca leve, gerando um
/// documento por vez, na requisição/envio — nunca em
/// lote (VM com 951 MB, decisão F6).
/// </summary>
public interface IGeradorFaturaPdf
{
    FaturaPdfDocumento Gerar(
        FaturaResult fatura, DateTime geradoEm);

    /// <summary>
    /// Gera com o estado do Pix já sincronizado
    /// (tarefa 4.3): QR e copia-e-cola só enquanto
    /// pagável; expirado/cancelado/indisponível sem
    /// QR. A padrão cai na geração sem Pix para
    /// dublês de teste antigos; produção sobrescreve.
    /// </summary>
    FaturaPdfDocumento Gerar(
        FaturaResult fatura, DateTime geradoEm,
        FaturaPdfPix? pix) =>
        Gerar(fatura, geradoEm);
}

/// <summary>
/// Conteúdo da fatura em PDF (tarefa 3.5, issue #294
/// com o desvio da decisão F4: sem link público — o
/// PDF completo vai anexado ao e-mail de aviso ou
/// baixado pelo vendedor, sem login do cliente final).
///
/// O documento declara a fotografia da emissão
/// (emissor, cliente final, item, valor, vencimento) e
/// a regra de encargos do contrato: após o vencimento,
/// multa e juros declarados, com o total calculado na
/// hora do pagamento pelo banco/provedor — o PDF não
/// promete valor atualizado ao vivo. O status é o
/// derivado do título no momento da geração (emitida,
/// enviada, vencida, paga, renegociada, cancelada),
/// com saldo restante na baixa parcial; fatura
/// renegociada/cancelada avisa para não pagar e aponta
/// a substituta, nunca um valor errado como devido.
/// O espaço do Pix (Fase 4, tarefa 4.3) traz QR e
/// copia-e-cola só enquanto a cobrança está válida
/// (até o vencimento, G1); depois, mostra o Pix
/// expirado, o total atualizado com encargos e o
/// acerto manual — nunca QR morto como pagável.
/// </summary>
public static class FaturaPdfConteudo
{
    public static string NomeArquivo(FaturaResult fatura) =>
        "fatura-" + fatura.Numero.Replace(
            "/", "-", StringComparison.Ordinal) + ".pdf";

    /// <summary>
    /// Status exibido da fatura, derivado do título
    /// (spec 3.5): a_vencer ainda não enviada é
    /// "emitida"; depois do primeiro envio registrado
    /// (aviso automático ou reenvio manual) é "enviada".
    /// Os demais acompanham o título.
    /// </summary>
    public static string StatusTexto(FaturaResult fatura) =>
        fatura.Status switch
        {
            "a_vencer" => fatura.PrimeiroEnvioEm is null
                ? "emitida (a vencer)"
                : "enviada (a vencer)",
            "vencida" => "vencida",
            "paga" => "paga",
            "renegociada" => "renegociada",
            "cancelada" => "cancelada",
            _ => fatura.Status,
        };

    public static IReadOnlyList<FaturaPdfLinha> MontarLinhas(
        FaturaResult fatura, DateTime geradoEm,
        FaturaPdfPix? pix = null)
    {
        var linhas = new List<FaturaPdfLinha>
        {
            new("Fatura de cobrança", 18, Negrito: true),
            new($"Fatura nº {fatura.Numero}", 12, Negrito: true),
            new(
                "Documento de cobrança — não é nota fiscal.",
                9.5),
            new(
                $"Status na geração: {StatusTexto(fatura)}",
                11, Negrito: true, EspacoAntes: 10),
        };

        if (fatura.Status == "renegociada")
        {
            linhas.Add(new FaturaPdfLinha(
                fatura.SubstituidaPorNumero is null
                    ? "Esta fatura foi renegociada e não deve " +
                      "ser paga; vale o acordo registrado " +
                      "com o emissor."
                    : "Esta fatura foi renegociada e não deve " +
                      "ser paga; vale a fatura substituta " +
                      fatura.SubstituidaPorNumero + ".",
                10.5, Negrito: true));
        }
        else if (fatura.Status == "cancelada")
        {
            linhas.Add(new FaturaPdfLinha(
                "Esta fatura está cancelada e não deve " +
                "ser paga.",
                10.5, Negrito: true));
        }
        else if (fatura.Status == "paga")
        {
            linhas.Add(new FaturaPdfLinha(
                "Cobrança quitada — nenhum valor em aberto " +
                "nesta fatura."));
        }

        if (fatura.FaturaOrigemNumero is not null)
        {
            linhas.Add(new FaturaPdfLinha(
                "Fatura substituta da fatura " +
                fatura.FaturaOrigemNumero + "."));
        }

        // Referência fiscal do vendedor (tarefa 3.6):
        // só aparece quando registrada — sem
        // referência, nada é inventado no PDF e vale
        // o aviso fixo do topo de que a fatura é
        // documento de cobrança, não nota fiscal.
        if (!string.IsNullOrWhiteSpace(
                fatura.ReferenciaFiscalTipo)
            && !string.IsNullOrWhiteSpace(
                fatura.ReferenciaFiscalNumero))
        {
            linhas.Add(new FaturaPdfLinha(
                "Referência fiscal do emissor: " +
                fatura.ReferenciaFiscalTipo + " " +
                fatura.ReferenciaFiscalNumero +
                " (documento emitido no sistema do " +
                "emissor)."));
        }

        linhas.Add(new FaturaPdfLinha(
            "Emissor", 12, Negrito: true, EspacoAntes: 14));
        linhas.Add(new FaturaPdfLinha(fatura.EmissorNome));
        linhas.Add(new FaturaPdfLinha(
            $"Documento: {fatura.EmissorDocumento}"));
        if (!string.IsNullOrWhiteSpace(fatura.EmissorEmail))
        {
            linhas.Add(new FaturaPdfLinha(
                $"E-mail: {fatura.EmissorEmail}"));
        }

        linhas.Add(new FaturaPdfLinha(
            "Cliente", 12, Negrito: true, EspacoAntes: 12));
        linhas.Add(new FaturaPdfLinha(fatura.ClienteFinalNome));
        if (!string.IsNullOrWhiteSpace(
                fatura.ClienteFinalDocumento))
        {
            linhas.Add(new FaturaPdfLinha(
                $"Documento: {fatura.ClienteFinalDocumento}"));
        }
        if (!string.IsNullOrWhiteSpace(fatura.ClienteFinalEmail))
        {
            linhas.Add(new FaturaPdfLinha(
                $"E-mail: {fatura.ClienteFinalEmail}"));
        }

        linhas.Add(new FaturaPdfLinha(
            "Cobrança", 12, Negrito: true, EspacoAntes: 12));
        linhas.Add(new FaturaPdfLinha(
            $"Item: {fatura.ItemDescricao}"));
        if (fatura.Quantidade is { } quantidade
            && fatura.PrecoUnitarioCentavos is { } preco)
        {
            var meses = fatura.Meses ?? 1;
            var desconto = fatura.DescontoPercentual is > 0
                ? $", desconto de " +
                  $"{FormatarPercentual(fatura.DescontoPercentual.Value)}"
                : string.Empty;
            linhas.Add(new FaturaPdfLinha(
                $"{quantidade} × " +
                $"{AvisosCobrancaService.FormatarReais(preco)}" +
                $" × {meses} mês(es){desconto}"));
        }
        if (fatura.PeriodoInicio is { } inicio
            && fatura.PeriodoFim is { } fim)
        {
            linhas.Add(new FaturaPdfLinha(
                $"Período: {FormatarData(inicio)} a " +
                $"{FormatarData(fim)}"));
        }
        linhas.Add(new FaturaPdfLinha(
            $"Título nº {fatura.TituloNumero} · competência " +
            string.Create(
                CultureInfo.InvariantCulture,
                $"{fatura.CompetenciaMes:00}/{fatura.CompetenciaAno:0000}")));
        linhas.Add(new FaturaPdfLinha(
            $"Vencimento: {FormatarData(fatura.Vencimento)}",
            11, Negrito: true));
        linhas.Add(new FaturaPdfLinha(
            "Valor: " +
            AvisosCobrancaService.FormatarReais(
                fatura.ValorCentavos),
            13, Negrito: true));
        if (fatura.SaldoCentavos != fatura.ValorCentavos
            && fatura.Status != "paga")
        {
            linhas.Add(new FaturaPdfLinha(
                "Saldo restante: " +
                AvisosCobrancaService.FormatarReais(
                    Math.Max(fatura.SaldoCentavos, 0)) +
                " (baixa parcial registrada; esta fatura " +
                "não está quitada)."));
        }

        linhas.Add(new FaturaPdfLinha(
            "Encargos após o vencimento",
            12, Negrito: true, EspacoAntes: 12));
        linhas.Add(new FaturaPdfLinha(
            "Após o vencimento, multa de " +
            $"{FormatarPercentual(fatura.MultaPercentual)} e " +
            "juros de " +
            $"{FormatarPercentual(fatura.JurosMensalPercentual)} " +
            "ao mês sobre o saldo, conforme o contrato. " +
            "O total com encargos é calculado na hora do " +
            "pagamento pelo banco/provedor."));

        linhas.Add(new FaturaPdfLinha(
            "Pagamento", 12, Negrito: true, EspacoAntes: 12));
        AdicionarLinhasPix(linhas, fatura, geradoEm, pix);
        linhas.Add(new FaturaPdfLinha(
            "Em caso de dúvida sobre esta cobrança, fale " +
            "com o emissor pelos contatos acima."));

        linhas.Add(new FaturaPdfLinha(
            $"Fatura emitida em {FormatarData(fatura.EmitidoEm)}" +
            $" · PDF gerado em {FormatarData(geradoEm)} " +
            "(America/Sao_Paulo), a partir da fotografia " +
            "da emissão — documento emitido não se " +
            "reescreve; o status acima é o do momento " +
            "da geração.",
            8.5, EspacoAntes: 16));

        return linhas;
    }

    /// <summary>
    /// Linhas do Pix (tarefa 4.3, G1/G2). Pagável só
    /// com copia-e-cola, fatura a vencer e geração até
    /// o vencimento — qualquer outra combinação cai no
    /// estado não pagável, sem QR nem copia-e-cola,
    /// mesmo se quem chamou passou a cobrança antiga.
    /// Sem estado informado (geração direta antiga), o
    /// derivado da fatura manda: vencida mostra o Pix
    /// expirado com o total atualizado calculado do
    /// saldo e da regra declarada; paga/cancelada/
    /// renegociada, não pagável; a vencer, indisponível
    /// (sem credencial, a fatura sai sem Pix — G2).
    /// </summary>
    private static void AdicionarLinhasPix(
        List<FaturaPdfLinha> linhas, FaturaResult fatura,
        DateTime geradoEm, FaturaPdfPix? pix)
    {
        // A trava é a data da geração contra o
        // vencimento, não o status derivado na leitura
        // (que usa o "hoje" do banco): PDF gerado até
        // o vencimento é pagável, depois nunca (G1).
        var pagavel = pix is { Estado: "pagavel" }
            && !string.IsNullOrWhiteSpace(pix.CopiaECola)
            && fatura.Status is not ("paga" or "cancelada"
                or "renegociada")
            && geradoEm.Date <= fatura.Vencimento.Date;
        if (pagavel)
        {
            linhas.Add(new FaturaPdfLinha(
                "Pix (QR Code): pague pelo QR abaixo ou " +
                "pelo copia e cola, na conta do emissor — " +
                "o dinheiro não passa pela plataforma.",
                10.5, Negrito: true));
            if (pix!.ValorCentavos is { } valorPix)
            {
                linhas.Add(new FaturaPdfLinha(
                    "Valor do Pix: " +
                    AvisosCobrancaService.FormatarReais(
                        valorPix),
                    11, Negrito: true));
            }
            linhas.Add(new FaturaPdfLinha(
                "Pix copia e cola:", 10.5, Negrito: true));
            linhas.Add(new FaturaPdfLinha(
                pix!.CopiaECola!, 8.5));
            linhas.Add(new FaturaPdfLinha(
                "Pix válido até o fim de " +
                FormatarData(fatura.Vencimento) +
                " (vencimento, America/Sao_Paulo). Depois " +
                "do vencimento o Pix expira e o acerto é " +
                "manual com o emissor, com os encargos " +
                "acima."));
            if (pix!.Ambiente == "teste")
            {
                linhas.Add(new FaturaPdfLinha(
                    "Ambiente de teste do provedor: esta " +
                    "cobrança não recebe dinheiro de " +
                    "verdade."));
            }
            return;
        }

        if (fatura.Status == "paga")
        {
            linhas.Add(new FaturaPdfLinha(
                "Pix: não pagável — cobrança já quitada, " +
                "nenhum valor em aberto nesta fatura."));
            return;
        }
        if (fatura.Status is "cancelada" or "renegociada")
        {
            linhas.Add(new FaturaPdfLinha(
                "Pix: não pagável — fatura " +
                fatura.Status +
                "; não pague por QR antigo."));
            return;
        }
        if (geradoEm.Date > fatura.Vencimento.Date
            || pix?.Estado == "expirada")
        {
            var total = pix?.TotalAtualizadoCentavos
                ?? TotalAtualizado(fatura, geradoEm);
            linhas.Add(new FaturaPdfLinha(
                "Pix expirado no vencimento (" +
                FormatarData(fatura.Vencimento) +
                ") — não pague por QR antigo.",
                10.5, Negrito: true));
            linhas.Add(new FaturaPdfLinha(
                "Total atualizado com encargos em " +
                FormatarData(geradoEm) + ": " +
                AvisosCobrancaService.FormatarReais(total) +
                " (saldo de " +
                AvisosCobrancaService.FormatarReais(
                    Math.Max(fatura.SaldoCentavos, 0)) +
                " + multa e juros da regra acima).",
                11, Negrito: true));
            linhas.Add(new FaturaPdfLinha(
                "Acerto manual com o emissor: combine o " +
                "pagamento do total atualizado pelos " +
                "contatos acima — depois do vencimento " +
                "não há Pix nem reemissão."));
            return;
        }
        if (pix?.Estado == "cancelada")
        {
            linhas.Add(new FaturaPdfLinha(
                "Pix: não pagável — cobrança cancelada; " +
                "acerto manual com o emissor."));
            return;
        }

        linhas.Add(new FaturaPdfLinha(
            "Pix: não disponível nesta fatura; acerto " +
            "manual com o emissor pelos contatos acima."));
    }

    /// <summary>
    /// Total atualizado de reserva, quando quem gerou
    /// não trouxe a composição exata dos lançamentos:
    /// saldo de principal + multa uma vez + juros pro
    /// rata (mês de 30 dias, decisão E3) sobre o
    /// saldo, com a regra declarada na fatura.
    /// </summary>
    private static long TotalAtualizado(
        FaturaResult fatura, DateTime geradoEm)
    {
        var saldo = Math.Max(fatura.SaldoCentavos, 0);
        var dias = Math.Max(
            (geradoEm.Date - fatura.Vencimento.Date).Days, 0);
        if (dias == 0 || saldo == 0)
            return saldo;
        var multa = (long)Math.Round(
            saldo * fatura.MultaPercentual / 100m,
            MidpointRounding.AwayFromZero);
        var juros = (long)Math.Round(
            saldo * fatura.JurosMensalPercentual / 100m
                * dias / 30m,
            MidpointRounding.AwayFromZero);
        return saldo + multa + juros;
    }

    private static string FormatarPercentual(decimal percentual) =>
        percentual.ToString(
            "0.##", CultureInfo.InvariantCulture) + "%";

    private static string FormatarData(DateTime data) =>
        data.ToString(
            "dd/MM/yyyy", CultureInfo.InvariantCulture);
}
