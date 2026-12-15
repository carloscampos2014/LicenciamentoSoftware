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
    IReadOnlyList<FaturaPdfLinha> Linhas);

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
/// Espaço do Pix reservado no desenho (QR e
/// copia-e-cola entram dentro do PDF na Fase 4).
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
        FaturaResult fatura, DateTime geradoEm)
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
        // Espaço reservado ao Pix da Fase 4 (QR Code e
        // copia-e-cola dentro do PDF, decisão F4): nesta
        // fase o campo existe no desenho, sem integração.
        linhas.Add(new FaturaPdfLinha(
            "Pix (QR Code e copia e cola): em breve."));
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

    private static string FormatarPercentual(decimal percentual) =>
        percentual.ToString(
            "0.##", CultureInfo.InvariantCulture) + "%";

    private static string FormatarData(DateTime data) =>
        data.ToString(
            "dd/MM/yyyy", CultureInfo.InvariantCulture);
}
