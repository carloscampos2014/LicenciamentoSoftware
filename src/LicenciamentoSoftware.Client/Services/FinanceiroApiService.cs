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

    public async Task<IReadOnlyList<TituloResult>?> TitulosDoContratoAsync(
        Guid contratoId, CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            $"financeiro/contratos/{contratoId}/titulos", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<TituloResult>>(ct);
    }

    public async Task<PagedResult<TituloResult>?> ListarTitulosAsync(
        string? situacao = null,
        string? clienteFinal = null,
        DateTime? vencimentoDe = null,
        DateTime? vencimentoAte = null,
        int pagina = 1,
        int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (situacao is not null) query["situacao"] = situacao;
        if (clienteFinal is not null) query["clienteFinal"] = clienteFinal;
        if (vencimentoDe is not null)
            query["vencimentoDe"] = vencimentoDe.Value.ToString(
                "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (vencimentoAte is not null)
            query["vencimentoAte"] = vencimentoAte.Value.ToString(
                "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        query["pagina"] = pagina.ToString(System.Globalization.CultureInfo.InvariantCulture);
        query["tamanhoPagina"] = tamanhoPagina.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var response = await http.GetAsync($"financeiro/titulos?{query}", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<PagedResult<TituloResult>>(ct);
    }

    /// <summary>
    /// Resumo do vendedor (tarefa 1.6). Null com a flag desligada
    /// ou em falha — a tela mostra o módulo inativo (D7).
    /// </summary>
    public async Task<ResumoFinanceiroResult?> ResumoAsync(
        CancellationToken ct = default)
    {
        var response = await http.GetAsync("financeiro/resumo", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<ResumoFinanceiroResult>(ct);
    }

    /// <summary>
    /// Receita prevista do vendedor (Fase 5, tarefa
    /// 5.1, H1): 12 meses com previsto (projeção dos
    /// contratos) e já faturado (títulos reais)
    /// separados. Null com a flag desligada ou em
    /// falha — a tela mostra o módulo inativo (D7).
    /// </summary>
    public async Task<ReceitaPrevistaResult?> ReceitaPrevistaAsync(
        CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            "financeiro/receita-prevista", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<ReceitaPrevistaResult>(ct);
    }

    /// <summary>
    /// Carteira vencida do vendedor (Fase 5, tarefa
    /// 5.2, decisão H4): faixas de atraso e estágios da
    /// régua somando o saldo que falta, com os contratos
    /// de cada agrupamento. Null com a flag desligada ou
    /// em falha — a tela mostra o módulo inativo (D7).
    /// </summary>
    public async Task<CarteiraVencidaResult?> CarteiraVencidaAsync(
        CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            "financeiro/carteira-vencida", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<CarteiraVencidaResult>(ct);
    }

    /// <summary>
    /// Taxa de recuperação e renovações do vendedor
    /// (Fase 5, tarefa 5.3, decisões H3 e H6): por mês
    /// de vencimento, quanto da coorte se resolveu em
    /// até 30 dias, e os contratos que renovam nos
    /// próximos 60 dias. Null com a flag desligada ou
    /// em falha — a tela mostra o módulo inativo (D7).
    /// </summary>
    public async Task<TaxaRecuperacaoResult?> TaxaRecuperacaoAsync(
        CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            "financeiro/taxa-recuperacao", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<TaxaRecuperacaoResult>(ct);
    }

    public async Task<(bool Sucesso, IReadOnlyList<TituloResult>? Titulos, string? Erro)>
        GerarProximoTituloAsync(
            Guid contratoId, DateTime? vencimento,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/contratos/{contratoId}/titulos/gerar-proximo",
            new GerarProximoTituloRequest(vencimento), ct);
        if (response.IsSuccessStatusCode)
        {
            var titulos = await response.Content
                .ReadFromJsonAsync<List<TituloResult>>(ct);
            return (true, titulos, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadFromJsonAsync<ErroResponse>(ct);
            return (false, null, body?.Erro ?? "Título deste período já foi gerado.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 } ? string.Join(" ", body.Erros) : "Dados inválidos.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, "Seu papel não permite gerar título.");
        return (false, null, "Módulo financeiro indisponível ou contrato não encontrado.");
    }

    public async Task<IReadOnlyList<BaixaResult>?> BaixasDoTituloAsync(
        Guid tituloId, CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            $"financeiro/titulos/{tituloId}/baixas", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<BaixaResult>>(ct);
    }

    public async Task<(bool Sucesso, BaixaRegistradaResult? Resultado, string? Erro)>
        RegistrarBaixaAsync(
            Guid tituloId, RegistrarBaixaRequest request,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/titulos/{tituloId}/baixas", request, ct);
        return await LerResultadoBaixaAsync(
            response, "Seu papel não permite dar baixa.", ct);
    }

    public async Task<(bool Sucesso, BaixaRegistradaResult? Resultado, string? Erro)>
        EstornarBaixaAsync(
            Guid baixaId, string motivo, CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/baixas/{baixaId}/estorno",
            new EstornarBaixaRequest(motivo), ct);
        return await LerResultadoBaixaAsync(
            response, "Só o Administrador pode estornar baixa.", ct);
    }

    public async Task<(bool Sucesso, QuantidadeAlteradaResult? Resultado, string? Erro)>
        AlterarQuantidadeAsync(
            Guid contratoId, AlterarQuantidadeRequest request,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/contratos/{contratoId}/quantidade", request, ct);
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<QuantidadeAlteradaResult>(ct);
            return (true, resultado, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadFromJsonAsync<ErroResponse>(ct);
            return (false, null,
                body?.Erro ?? "Título de ampliação já gerado para este período.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, "Seu papel não permite alterar quantidade.");
        return (false, null,
            "Módulo financeiro indisponível ou contrato não encontrado.");
    }

    /// <summary>
    /// Régua do contrato (tarefas 2.1/2.6). Null com a flag
    /// desligada ou contrato de outro vendedor.
    /// </summary>
    public async Task<ReguaContratoResult?> ReguaContratoAsync(
        Guid contratoId, CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            $"financeiro/contratos/{contratoId}/regua", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<ReguaContratoResult>(ct);
    }

    /// <summary>
    /// Lista de inadimplência (tarefa 2.6). Null com a flag
    /// desligada — a tela mostra o módulo inativo (D7).
    /// </summary>
    public async Task<IReadOnlyList<InadimplenciaItemResult>?>
        InadimplenciaAsync(CancellationToken ct = default)
    {
        var response = await http.GetAsync("financeiro/inadimplencia", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<InadimplenciaItemResult>>(ct);
    }

    /// <summary>
    /// Sugestões de cancelamento (Fase 5, tarefa 5.5,
    /// decisão H5): contratos além do prazo de
    /// cancelamento aguardando a decisão humana —
    /// nenhum job cancela. Null com a flag desligada —
    /// a tela mostra o módulo inativo (D7).
    /// </summary>
    public async Task<IReadOnlyList<SugestaoCancelamentoResult>?>
        SugestoesCancelamentoAsync(
            CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            "financeiro/sugestoes-cancelamento", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<SugestaoCancelamentoResult>>(
                ct);
    }

    /// <summary>
    /// Elegíveis à migração de periodicidade (Fase 5,
    /// tarefa 5.6, decisão H7): mensais ativos, em
    /// dia, com período pago e fora do teste, dos
    /// dados reais; incluirInelegiveis mostra também
    /// quem não é elegível, com os motivos. Null com
    /// a flag desligada — a tela mostra o módulo
    /// inativo (D7). Nenhum envio de campanha.
    /// </summary>
    public async Task<
        IReadOnlyList<ContratoElegivelMigracaoResult>?>
        ElegiveisMigracaoAsync(
            bool incluirInelegiveis,
            CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            "financeiro/migracao-periodicidade/elegiveis" +
            $"?incluirInelegiveis={incluirInelegiveis}",
            ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<
                List<ContratoElegivelMigracaoResult>>(ct);
    }

    /// <summary>
    /// Registra a troca de periodicidade valendo só do
    /// período seguinte (tarefa 5.6, H7).
    /// Operador/Administrador; Leitor recebe o erro de
    /// papel.
    /// </summary>
    public async Task<(
        bool Sucesso,
        MigracaoPeriodicidadeRegistradaResult? Resultado,
        string? Erro)>
        AplicarMigracaoPeriodicidadeAsync(
            Guid contratoId,
            AplicarMigracaoPeriodicidadeRequest request,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/contratos/{contratoId}" +
            "/migracao-periodicidade",
            request, ct);
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<
                    MigracaoPeriodicidadeRegistradaResult>(ct);
            return (true, resultado, null);
        }
        if (response.StatusCode
                == System.Net.HttpStatusCode
                    .UnprocessableEntity)
        {
            var body = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode
                == System.Net.HttpStatusCode.Forbidden)
            return (false, null,
                "Seu papel não permite aplicar a troca " +
                "de periodicidade.");
        return (false, null,
            "Módulo financeiro indisponível ou contrato " +
            "não encontrado.");
    }

    /// <summary>
    /// Cancela a troca ainda pendente (tarefa 5.6),
    /// antes do próximo título nascer.
    /// </summary>
    public async Task<(bool Sucesso, string? Erro)>
        CancelarMigracaoPendenteAsync(
            Guid contratoId,
            CancellationToken ct = default)
    {
        var response = await http.PostAsync(
            $"financeiro/contratos/{contratoId}" +
            "/migracao-periodicidade/cancelar-pendente",
            null, ct);
        if (response.IsSuccessStatusCode)
            return (true, null);
        if (response.StatusCode
                == System.Net.HttpStatusCode
                    .UnprocessableEntity)
        {
            var body = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return (false,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode
                == System.Net.HttpStatusCode.Forbidden)
            return (false,
                "Seu papel não permite cancelar a troca " +
                "pendente.");
        return (false,
            "Módulo financeiro indisponível ou contrato " +
            "não encontrado.");
    }

    /// <summary>
    /// Corrige o e-mail de cobrança e/ou o opt-out do
    /// cliente final do contrato (tarefa 3.3, decisão F3).
    /// Operador/Administrador; Leitor recebe o erro de papel.
    /// </summary>
    public async Task<(bool Sucesso, ClienteFinalAvisosResult? Resultado, string? Erro)>
        AtualizarAvisosClienteFinalAsync(
            Guid contratoId, string? emailCobranca,
            bool avisosOptOut, CancellationToken ct = default)
    {
        var response = await http.PutAsJsonAsync(
            $"financeiro/contratos/{contratoId}/avisos-cliente-final",
            new AtualizarAvisosClienteFinalRequest(
                emailCobranca, avisosOptOut), ct);
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<ClienteFinalAvisosResult>(ct);
            return (true, resultado, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null,
                "Seu papel não permite corrigir o e-mail de cobrança.");
        return (false, null,
            "Módulo financeiro indisponível ou contrato não encontrado.");
    }

    public async Task<(bool Sucesso, ReguaContratoResult? Regua, string? Erro)>
        ConfirmarEstagioAsync(
            Guid contratoId, int estagio, string motivo,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/contratos/{contratoId}/regua/confirmar-estagio",
            new ConfirmarEstagioRequest(estagio, motivo), ct);
        return await LerResultadoReguaAsync(
            response,
            "Seu papel não permite confirmar este estágio " +
            "(cancelamento é só do Administrador).", ct);
    }

    public async Task<(bool Sucesso, ReguaContratoResult? Regua, string? Erro)>
        ReverterConfirmacaoAsync(
            Guid contratoId, string motivo,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/contratos/{contratoId}/regua/reverter-confirmacao",
            new ReverterConfirmacaoRequest(motivo), ct);
        return await LerResultadoReguaAsync(
            response, "Só o Administrador pode reverter confirmação.", ct);
    }

    /// <summary>
    /// Renegociação do título (tarefa 2.7, decisão E4):
    /// Operador/Administrador; Leitor recebe o erro de papel.
    /// </summary>
    public async Task<(bool Sucesso, RenegociacaoRegistradaResult? Resultado, string? Erro)>
        RenegociarTituloAsync(
            Guid tituloId, RenegociarTituloRequest request,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/titulos/{tituloId}/renegociar", request, ct);
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<RenegociacaoRegistradaResult>(ct);
            return (true, resultado, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, "Seu papel não permite renegociar título.");
        return (false, null,
            "Módulo financeiro indisponível ou título não encontrado.");
    }


    /// <summary>
    /// Faturas do vendedor (tarefa 3.4), com status
    /// derivado. Null com a flag desligada ou em falha.
    /// </summary>
    public async Task<PagedResult<FaturaResult>?> ListarFaturasAsync(
        string? status = null,
        string? clienteFinal = null,
        int pagina = 1,
        int tamanhoPagina = 50,
        CancellationToken ct = default)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (status is not null) query["status"] = status;
        if (clienteFinal is not null) query["clienteFinal"] = clienteFinal;
        query["pagina"] = pagina.ToString(System.Globalization.CultureInfo.InvariantCulture);
        query["tamanhoPagina"] = tamanhoPagina.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var response = await http.GetAsync($"financeiro/faturas?{query}", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<PagedResult<FaturaResult>>(ct);
    }

    /// <summary>
    /// Emite sob demanda a fatura de título anterior à
    /// Fase 3 (F5); título que já tem fatura devolve a
    /// existente. Operador/Administrador; Leitor recebe
    /// o erro de papel.
    /// </summary>
    public async Task<(bool Sucesso, FaturaResult? Fatura, string? Erro)>
        EmitirFaturaTituloAsync(
            Guid tituloId, CancellationToken ct = default)
    {
        var response = await http.PostAsync(
            $"financeiro/titulos/{tituloId}/fatura/emitir",
            null, ct);
        if (response.IsSuccessStatusCode)
        {
            var fatura = await response.Content
                .ReadFromJsonAsync<FaturaResult>(ct);
            return (true, fatura, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, "Seu papel não permite emitir fatura.");
        return (false, null,
            "Módulo financeiro indisponível ou título não encontrado.");
    }

    /// <summary>
    /// PDF da fatura gerado na hora (tarefa 3.5,
    /// F4/F6), para o vendedor enviar pelos canais
    /// dele (ex.: WhatsApp). Leitor baixa; devolve os
    /// bytes e o nome do arquivo, sem link público.
    /// </summary>
    public async Task<(bool Sucesso, byte[]? Conteudo,
        string? NomeArquivo, string? Erro)>
        BaixarFaturaPdfAsync(
            Guid faturaId, CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            $"financeiro/faturas/{faturaId}/pdf", ct);
        if (response.IsSuccessStatusCode)
        {
            var conteudo = await response.Content
                .ReadAsByteArrayAsync(ct);
            var nome = response.Content.Headers
                .ContentDisposition?.FileNameStar
                ?? response.Content.Headers
                    .ContentDisposition?.FileName?.Trim('"')
                ?? "fatura.pdf";
            return (true, conteudo, nome, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, null,
                "Seu papel não permite baixar a fatura.");
        return (false, null, null,
            "Módulo financeiro indisponível ou fatura não encontrada.");
    }

    /// <summary>
    /// Reenvio manual da fatura em PDF por e-mail
    /// (tarefa 3.5, F3/F4). Operador/Administrador;
    /// Leitor recebe o erro de papel. Devolve o
    /// destinatário quando envia.
    /// </summary>
    public async Task<(bool Sucesso, string? Destinatario,
        string? Erro)>
        ReenviarFaturaAsync(
            Guid faturaId, CancellationToken ct = default)
    {
        var response = await http.PostAsync(
            $"financeiro/faturas/{faturaId}/reenviar",
            null, ct);
        if (response.IsSuccessStatusCode)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ReenvioFaturaResponse>(ct);
            return (true, corpo?.Destinatario, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null,
                "Seu papel não permite reenviar a fatura.");
        if (response.StatusCode
            == System.Net.HttpStatusCode.UnprocessableEntity
            || (int)response.StatusCode == 502)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                corpo?.Erros is { Count: > 0 }
                    ? string.Join(" ", corpo.Erros)
                    : "Não foi possível reenviar a fatura.");
        }
        return (false, null,
            "Módulo financeiro indisponível ou fatura não encontrada.");
    }

    /// <summary>
    /// Referência do documento fiscal do vendedor na
    /// fatura (tarefa 3.6): tipo (NF-e/NFS-e/recibo) +
    /// número/chave; os dois vazios limpam.
    /// Operador/Administrador; Leitor recebe o erro de
    /// papel. A fatura é documento de cobrança, não
    /// nota fiscal.
    /// </summary>
    public async Task<(bool Sucesso, FaturaResult? Fatura,
        string? Erro)>
        RegistrarReferenciaFiscalAsync(
            Guid faturaId, string? tipo, string? numero,
            CancellationToken ct = default)
    {
        var response = await http.PutAsJsonAsync(
            $"financeiro/faturas/{faturaId}/referencia-fiscal",
            new RegistrarReferenciaFiscalRequest(tipo, numero),
            ct);
        if (response.IsSuccessStatusCode)
        {
            var fatura = await response.Content
                .ReadFromJsonAsync<FaturaResult>(ct);
            return (true, fatura, null);
        }
        if (response.StatusCode
            == System.Net.HttpStatusCode.Forbidden)
            return (false, null,
                "Seu papel não permite registrar a " +
                "referência fiscal.");
        if (response.StatusCode
            == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                corpo?.Erros is { Count: > 0 }
                    ? string.Join(" ", corpo.Erros)
                    : "Referência fiscal inválida.");
        }
        return (false, null,
            "Módulo financeiro indisponível ou fatura " +
            "não encontrada.");
    }

    /// <summary>
    /// Botão "consultar agora" (tarefa 4.6, G4): força
    /// a consulta da cobrança Pix da fatura no
    /// provedor e concilia na hora. Operador/
    /// Administrador; Leitor recebe o erro de papel.
    /// </summary>
    public async Task<(bool Sucesso,
        ConsultaPixFaturaResult? Consulta, string? Erro)>
        ConsultarPixFaturaAsync(
            Guid faturaId, CancellationToken ct = default)
    {
        var response = await http.PostAsync(
            $"financeiro/faturas/{faturaId}/pix/consultar",
            null, ct);
        if (response.IsSuccessStatusCode)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ConsultaPixFaturaResult>(
                    ct);
            return (true, corpo, null);
        }
        if (response.StatusCode
            == System.Net.HttpStatusCode.Forbidden)
            return (false, null,
                "Seu papel não permite consultar o " +
                "provedor Pix.");
        if ((int)response.StatusCode == 502)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                corpo?.Erros is { Count: > 0 }
                    ? string.Join(" ", corpo.Erros)
                    : "Não foi possível consultar o provedor.");
        }
        return (false, null,
            "Módulo financeiro indisponível, fatura " +
            "não encontrada ou sem cobrança Pix.");
    }

    /// <summary>
    /// Fila de conciliação manual (tarefa 4.7): estado
    /// pendente, resolvida (inclui as revertidas
    /// automaticamente) ou todas. Null com a flag
    /// desligada ou em falha — a tela mostra o módulo
    /// inativo (D7). Leitor lê; resolver é ação à parte.
    /// </summary>
    public async Task<IReadOnlyList<ItemFilaConciliacaoResult>?>
        ListarConciliacaoAsync(
            string estado, CancellationToken ct = default)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["estado"] = estado;
        var response = await http.GetAsync(
            $"financeiro/conciliacao?{query}", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<List<ItemFilaConciliacaoResult>>(ct);
    }

    /// <summary>
    /// Resolve um item da fila (tarefa 4.7) com uma das
    /// ações possíveis dele e motivo obrigatório.
    /// Operador/Administrador; cancelar_baixa é só do
    /// Administrador — Leitor e Operador fora do papel
    /// recebem o erro de papel.
    /// </summary>
    public async Task<(bool Sucesso,
        ItemFilaConciliacaoResult? Item, string? Erro)>
        ResolverConciliacaoAsync(
            Guid id, ResolverConciliacaoRequest request,
            CancellationToken ct = default)
    {
        var response = await http.PostAsJsonAsync(
            $"financeiro/conciliacao/{id}/resolver",
            request, ct);
        if (response.IsSuccessStatusCode)
        {
            var item = await response.Content
                .ReadFromJsonAsync<ItemFilaConciliacaoResult>(
                    ct);
            return (true, item, null);
        }
        if (response.StatusCode
            == System.Net.HttpStatusCode.Forbidden)
            return (false, null,
                "Seu papel não permite resolver este item " +
                "(cancelar a baixa é só do Administrador).");
        if (response.StatusCode
            == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                corpo?.Erros is { Count: > 0 }
                    ? string.Join(" ", corpo.Erros)
                    : "Não foi possível resolver o item.");
        }
        return (false, null,
            "Módulo financeiro indisponível ou item " +
            "de conciliação não encontrado.");
    }

    // Provedor Pix (tarefa 4.2, G3/G7): só o
    // AdministradorCliente acessa; a credencial só
    // entra, nunca volta da API.
    public async Task<ProvedorPixResult?> ProvedorPixAsync(
        CancellationToken ct = default)
    {
        var response = await http.GetAsync(
            "financeiro/provedor-pix", ct);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content
            .ReadFromJsonAsync<ProvedorPixResult>(ct);
    }

    public async Task<(bool Sucesso, CredencialProvedorResult? Result, string? Erro)>
        SalvarCredencialProvedorAsync(
            string ambiente, string accessToken,
            string segredoWebhook,
            CancellationToken ct = default)
    {
        var response = await http.PutAsJsonAsync(
            $"financeiro/provedor-pix/credenciais/{ambiente}",
            new SalvarCredencialProvedorRequest(
                accessToken, segredoWebhook),
            ct);
        return await LerResultadoCredencialAsync(
            response, ct);
    }

    public async Task<(bool Sucesso, CredencialProvedorResult? Result, string? Erro)>
        TestarCredencialProvedorAsync(
            string ambiente, CancellationToken ct = default)
    {
        var response = await http.PostAsync(
            $"financeiro/provedor-pix/credenciais/{ambiente}/testar",
            null, ct);
        return await LerResultadoCredencialAsync(
            response, ct);
    }

    public async Task<(bool Sucesso, ProvedorPixResult? Result, string? Erro)>
        RemoverCredencialProvedorAsync(
            string ambiente, CancellationToken ct = default)
    {
        var response = await http.DeleteAsync(
            $"financeiro/provedor-pix/credenciais/{ambiente}",
            ct);
        return await LerResultadoProvedorPixAsync(
            response, ct);
    }

    public async Task<(bool Sucesso, ProvedorPixResult? Result, string? Erro)>
        TrocarAmbienteProvedorAsync(
            string ambiente, CancellationToken ct = default)
    {
        var response = await http.PutAsJsonAsync(
            "financeiro/provedor-pix/ambiente",
            new TrocarAmbienteProvedorRequest(ambiente),
            ct);
        return await LerResultadoProvedorPixAsync(
            response, ct);
    }

    private static async Task<(bool, CredencialProvedorResult?, string?)>
        LerResultadoCredencialAsync(
            HttpResponseMessage response,
            CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<CredencialProvedorResult>(
                    ct);
            return (true, resultado, null);
        }
        return (false, null,
            await ErroProvedorPixAsync(response, ct));
    }

    private static async Task<(bool, ProvedorPixResult?, string?)>
        LerResultadoProvedorPixAsync(
            HttpResponseMessage response,
            CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<ProvedorPixResult>(ct);
            return (true, resultado, null);
        }
        return (false, null,
            await ErroProvedorPixAsync(response, ct));
    }

    private static async Task<string> ErroProvedorPixAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode
            == System.Net.HttpStatusCode.Forbidden)
            return "Só o Administrador da conta configura " +
                   "o provedor Pix.";
        if (response.StatusCode
            == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var corpo = await response.Content
                .ReadFromJsonAsync<ErrosResponse>(ct);
            return corpo?.Erros is { Count: > 0 }
                ? string.Join(" ", corpo.Erros)
                : "Dados inválidos.";
        }
        return "Módulo financeiro indisponível ou " +
               "credencial não encontrada.";
    }

    private sealed record ReenvioFaturaResponse(
        string? FaturaNumero, string? Destinatario);

    private static async Task<(bool, ReguaContratoResult?, string?)>
        LerResultadoReguaAsync(
            HttpResponseMessage response, string erroPapel,
            CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var regua = await response.Content
                .ReadFromJsonAsync<ReguaContratoResult>(ct);
            return (true, regua, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, erroPapel);
        return (false, null,
            "Módulo financeiro indisponível ou contrato não encontrado.");
    }

    private static async Task<(bool, BaixaRegistradaResult?, string?)>
        LerResultadoBaixaAsync(
            HttpResponseMessage response, string erroPapel,
            CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var resultado = await response.Content
                .ReadFromJsonAsync<BaixaRegistradaResult>(ct);
            return (true, resultado, null);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var body = await response.Content.ReadFromJsonAsync<ErrosResponse>(ct);
            return (false, null,
                body?.Erros is { Count: > 0 }
                    ? string.Join(" ", body.Erros)
                    : "Dados inválidos.");
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return (false, null, erroPapel);
        return (false, null,
            "Módulo financeiro indisponível ou título não encontrado.");
    }

    private sealed record ErroResponse(string Erro);
    private sealed record ErrosResponse(IReadOnlyList<string> Erros);
}
