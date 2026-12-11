using System.Net.Http.Json;
using System.Web;
using LicenciamentoSoftware.Client.Models.Common;
using LicenciamentoSoftware.Client.Models.Financeiro;

namespace LicenciamentoSoftware.Client.Services;

/// <summary>Proxy HTTP para os endpoints do módulo financeiro (Fase 1).</summary>
public sealed class FinanceiroApiService(HttpClient http)
{
    /// <summary>
    /// Flag do módulo + sugestões de régua. Null em qualquer falha —
    /// a tela trata como módulo inativo e esconde o menu (D7).
    /// </summary>
    public async Task<StatusFinanceiroResult?> StatusAsync(CancellationToken ct = default)
    {
        try
        {
            return await http.GetFromJsonAsync<StatusFinanceiroResult>(
                "financeiro/status", ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<LicencaDisponivelResult>?> LicencasDisponiveisAsync(
        CancellationToken ct = default)
    {
        var response = await http.GetAsync("financeiro/licencas-disponiveis", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<LicencaDisponivelResult>>(ct);
    }

    public async Task<PagedResult<ContratoResult>?> ListarContratosAsync(
        string? status = null,
        string? clienteFinal = null,
        string? periodicidade = null,
        int pagina = 1,
        int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (status is not null) query["status"] = status;
        if (clienteFinal is not null) query["clienteFinal"] = clienteFinal;
        if (periodicidade is not null) query["periodicidade"] = periodicidade;
        query["pagina"] = pagina.ToString(System.Globalization.CultureInfo.InvariantCulture);
        query["tamanhoPagina"] = tamanhoPagina.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var response = await http.GetAsync($"financeiro/contratos?{query}", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<PagedResult<ContratoResult>>(ct);
    }

    public async Task<ContratoDetalheResult?> BuscarContratoAsync(
        Guid id, CancellationToken ct = default)
    {
        var response = await http.GetAsync($"financeiro/contratos/{id}", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadFromJsonAsync<ContratoDetalheResult>(ct);
    }

    public async Task<IReadOnlyList<EventoTrilhaResult>?> TrilhaContratoAsync(
        Guid id, CancellationToken ct = default)
    {
        var response = await http.GetAsync($"financeiro/contratos/{id}/trilha", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<EventoTrilhaResult>>(ct);
    }

    public async Task<(bool Sucesso, ContratoDetalheResult? Result, string? Erro, IReadOnlyList<string>? Erros)>
        CriarContratoAsync(CriarContratoRequest request, CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync("financeiro/contratos", request, ct);
        if (response.IsSuccessStatusCode)
        {
            var result = await response.Content
                .ReadFromJsonAsync<ContratoDetalheResult>(ct);
            return (true, result, null, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadFromJsonAsync<ErroResponse>(ct);
            return (false, null, body?.Erro ?? "Conflito.", null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null, null, body?.Erros);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return (false, null, "Módulo financeiro indisponível ou licença não encontrada.", null);
        return (false, null, "Erro inesperado.", null);
    }

    private sealed record ErroResponse(string Erro);
    private sealed record ErrosResponse(IReadOnlyList<string> Erros);
}
