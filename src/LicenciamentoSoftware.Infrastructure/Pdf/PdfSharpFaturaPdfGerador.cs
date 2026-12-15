using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Snippets.Font;

namespace LicenciamentoSoftware.Infrastructure.Pdf;

/// <summary>
/// Geração do PDF da fatura sob demanda (Fase 3,
/// tarefa 3.5, decisões F4/F6), com PDFsharp 6.2.4
/// (licença MIT — a linha 6.5+ mudou para AGPL ou
/// licença comercial, por isso a versão é fixada e
/// não deve subir sem revisão de licença; QuestPDF
/// foi descartada pela licença Community com teto de
/// receita e pela dependência nativa pesada, e iText
/// pela AGPL).
///
/// Biblioteca gerenciada, sem dependência nativa:
/// um documento A4 por vez, na requisição/envio,
/// nunca em lote — pressão de memória mínima na VM
/// de 951 MB. Nenhum arquivo é guardado (F6): os
/// bytes saem da fotografia imutável da fatura.
///
/// Fonte: o build Core do PDFsharp não resolve fonte
/// do sistema no Linux; o FailsafeFontResolver que
/// acompanha a biblioteca mapeia qualquer pedido
/// para a Segoe WP embutida, então o PDF sai igual
/// na VM, no CI e em qualquer hospedagem, sem
/// depender de fonte instalada.
/// </summary>
public sealed class PdfSharpFaturaPdfGerador : IGeradorFaturaPdf
{
    private const double Margem = 48;
    private const string Familia = "Segoe WP";

    static PdfSharpFaturaPdfGerador()
    {
        // O resolver é global e só pode ser definido
        // uma vez, antes do primeiro XFont.
        if (GlobalFontSettings.FontResolver is null)
            GlobalFontSettings.FontResolver =
                new FailsafeFontResolver();
    }

    private sealed record Trecho(
        FaturaPdfLinha Linha, string Texto,
        double EspacoAntes, double Altura);

    public FaturaPdfDocumento Gerar(
        FaturaResult fatura, DateTime geradoEm)
    {
        var linhas = FaturaPdfConteudo.MontarLinhas(
            fatura, geradoEm);

        using var documento = new PdfDocument();
        documento.Info.Title = $"Fatura {fatura.Numero}";
        documento.Info.Subject =
            "Fatura de cobrança — não é nota fiscal";
        documento.Info.Author = fatura.EmissorNome;

        // Mede e quebra as linhas numa página de
        // referência, depois desenha paginando: dado
        // fotografado excepcionalmente longo abre página
        // nova em vez de sumir do documento.
        var referencia = documento.AddPage();
        referencia.Size = PdfSharp.PageSize.A4;
        var largura = referencia.Width.Point - (2 * Margem);
        var alturaUtil =
            referencia.Height.Point - (2 * Margem);
        List<Trecho> trechos;
        using (var grafico = XGraphics.FromPdfPage(referencia))
        {
            trechos = QuebrarLinhas(grafico, linhas, largura);
        }
        documento.Pages.RemoveAt(0);

        var paginaAtual = new List<Trecho>();
        var alturaAtual = 0.0;
        foreach (var trecho in trechos)
        {
            if (paginaAtual.Count > 0
                && alturaAtual + trecho.Altura > alturaUtil)
            {
                DesenharPagina(documento, paginaAtual, largura);
                paginaAtual = [];
                alturaAtual = 0;
            }
            paginaAtual.Add(trecho);
            alturaAtual += trecho.Altura;
        }
        if (paginaAtual.Count > 0 || documento.PageCount == 0)
            DesenharPagina(documento, paginaAtual, largura);

        using var memoria = new MemoryStream();
        documento.Save(memoria, false);
        return new FaturaPdfDocumento(
            FaturaPdfConteudo.NomeArquivo(fatura),
            memoria.ToArray(),
            linhas);
    }

    private static void DesenharPagina(
        PdfDocument documento, List<Trecho> trechos,
        double largura)
    {
        var pagina = documento.AddPage();
        pagina.Size = PdfSharp.PageSize.A4;
        using var grafico = XGraphics.FromPdfPage(pagina);
        var y = Margem;
        foreach (var trecho in trechos)
        {
            y += trecho.EspacoAntes;
            grafico.DrawString(
                trecho.Texto,
                FonteDe(trecho.Linha),
                XBrushes.Black,
                new XRect(
                    Margem, y, largura,
                    trecho.Linha.Tamanho + 4),
                XStringFormats.TopLeft);
            y += trecho.Altura - trecho.EspacoAntes;
        }
    }

    private static List<Trecho> QuebrarLinhas(
        XGraphics grafico,
        IReadOnlyList<FaturaPdfLinha> linhas, double largura)
    {
        var trechos = new List<Trecho>();
        foreach (var linha in linhas)
        {
            var fonte = FonteDe(linha);
            var primeiro = true;
            foreach (var texto in Quebrar(
                         grafico, fonte, linha.Texto, largura))
            {
                var espaco = primeiro ? linha.EspacoAntes : 0;
                trechos.Add(new Trecho(
                    linha, texto, espaco,
                    linha.Tamanho + 5 + espaco));
                primeiro = false;
            }
        }
        return trechos;
    }

    private static XFont FonteDe(FaturaPdfLinha linha) =>
        new(
            Familia, linha.Tamanho,
            linha.Negrito
                ? XFontStyleEx.Bold
                : XFontStyleEx.Regular);

    private static IEnumerable<string> Quebrar(
        XGraphics grafico, XFont fonte, string texto,
        double largura)
    {
        if (grafico.MeasureString(texto, fonte).Width <= largura)
        {
            yield return texto;
            yield break;
        }

        var atual = string.Empty;
        foreach (var palavra in texto.Split(' '))
        {
            var candidato = atual.Length == 0
                ? palavra
                : atual + " " + palavra;
            if (atual.Length > 0
                && grafico.MeasureString(candidato, fonte).Width
                    > largura)
            {
                yield return atual;
                atual = palavra;
            }
            else
            {
                atual = candidato;
            }
        }
        if (atual.Length > 0)
            yield return atual;
    }
}
