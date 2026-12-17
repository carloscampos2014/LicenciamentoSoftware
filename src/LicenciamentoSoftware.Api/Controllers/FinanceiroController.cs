using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Queries;
using LicenciamentoSoftware.Application.Financeiro.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LicenciamentoSoftware.Api.Controllers;

/// <summary>
/// Módulo financeiro do vendedor (Fase 1, tarefas 1.1 a 1.6).
/// Todos os endpoints atrás da flag por vendedor: flag desligada,
/// o módulo responde como indisponível (404), sem vazar dado
/// financeiro (decisão D7). Papéis: Leitor consulta, OperadorCliente
/// cadastra contrato, gera título, dá baixa e altera quantidade;
/// estorno é só do
/// AdministradorCliente. Inadimplência (tarefa 2.6): Leitor
/// lista, OperadorCliente confirma restrito/suspenso,
/// cancelamento e reversão são só do AdministradorCliente.
/// Renegociação (tarefa 2.7) é do OperadorCliente.
/// Avisos de cobrança (tarefa 3.3): corrigir o e-mail e
/// registrar opt-out do cliente final é do
/// OperadorCliente; a lista de inadimplência mostra o
/// último aviso (falha/supressão, decisão F7).
/// Faturas (tarefa 3.4): Leitor lista/detalha, emitir a
/// de título antigo sob demanda é do OperadorCliente.
/// Entrega em PDF (tarefa 3.5, F4/F6): Leitor baixa o
/// PDF gerado na hora, OperadorCliente reenvia por
/// e-mail com o PDF anexado; nenhum endpoint público
/// e nenhum link — o cliente final recebe o arquivo.
/// Referência fiscal (tarefa 3.6): OperadorCliente
/// registra/corrige/limpa o tipo + número do documento
/// fiscal do vendedor na fatura; Leitor só vê. A fatura
/// é documento de cobrança, não nota fiscal.
/// Provedor Pix (tarefa 4.2, decisões G3/G7): tela e
/// endpoints só do AdministradorCliente — Operador e
/// Leitor nem veem o estado. Credencial colada pelo
/// vendedor, criptografada, nunca devolvida; ambiente
/// ativo um só, produção só testada.
/// Conferência com o provedor (tarefa 4.6, G4): o
/// botão "consultar agora" da fatura é do
/// OperadorCliente (é quem dá baixa, D7) e concilia
/// pela mesma rotina do webhook e do job diário.
/// Conciliação manual (tarefa 4.7, G5/G6): Leitor
/// lista a fila e o histórico, OperadorCliente
/// resolve (vincular, baixar parcial, crédito para o
/// título seguinte, devolver, confirmar) e cancelar
/// a baixa é só do AdministradorCliente, igual ao
/// estorno (D7). A plataforma nunca movimenta
/// dinheiro — devolver é registro.
/// Receita prevista (Fase 5, tarefa 5.1, H1): Leitor
/// consulta o painel de 12 meses com previsto
/// (projeção dos contratos ativos e pagantes) e já
/// faturado (títulos reais) em colunas separadas,
/// quebrado por periodicidade e tipo de contagem.
/// Carteira vencida (Fase 5, tarefa 5.2, H4): Leitor
/// consulta quanto está vencido por faixa de atraso e
/// por estágio da régua, somando o saldo que falta,
/// com os contratos de cada agrupamento.
/// Taxa de recuperação e renovações (Fase 5, tarefa
/// 5.3, H3/H6): Leitor consulta, por mês de
/// vencimento, quanto da coorte se resolveu em até 30
/// dias (por valor e por quantidade) e os contratos
/// que renovam nos próximos 60 dias, anuais em
/// destaque.
/// Sugestões de cancelamento (Fase 5, tarefa 5.5, H5):
/// Leitor lista os contratos além do prazo de
/// cancelamento (padrão de 90 dias) que aguardam a
/// decisão do vendedor; nenhum job cancela — cancelar
/// continua exigindo clique e motivo do
/// AdministradorCliente no endpoint de confirmação.
/// Migração de periodicidade (Fase 5, tarefa 5.6, H7):
/// Leitor lista os mensais elegíveis dos dados reais
/// (com os inelegíveis e motivos, se pedir);
/// OperadorCliente registra a troca — periodicidade
/// destino e novo preço definidos pelo vendedor, que
/// comunica a oferta fora da plataforma — valendo só
/// do período seguinte, e cancela a pendência antes
/// do próximo título. Nenhum envio de campanha.
/// IdCliente/IdUsuario sempre do JWT.
/// </summary>
[ApiController]
[Route("financeiro")]
// Policy da classe é a menos restritiva (Leitor) — ver UsuariosController:
// [Authorize] da classe e da ação se somam (AND). A escrita carrega
// explicitamente "OperadorCliente" abaixo.
[Authorize(Policy = "Leitor")]
public sealed class FinanceiroController : ControllerBase
{
    private readonly ObterStatusFinanceiroHandler _statusHandler;
    private readonly ListarLicencasDisponiveisHandler _licencasHandler;
    private readonly ListarContratosHandler _listarHandler;
    private readonly CriarContratoHandler _criarHandler;
    private readonly BuscarContratoPorIdHandler _buscarHandler;
    private readonly ListarTrilhaContratoHandler _trilhaHandler;
    private readonly GerarProximoTituloHandler _gerarTituloHandler;
    private readonly ListarTitulosHandler _listarTitulosHandler;
    private readonly ListarTitulosContratoHandler _titulosContratoHandler;
    private readonly RegistrarBaixaHandler _registrarBaixaHandler;
    private readonly EstornarBaixaHandler _estornarBaixaHandler;
    private readonly ListarBaixasTituloHandler _baixasTituloHandler;
    private readonly AlterarQuantidadeHandler _quantidadeHandler;
    private readonly ObterResumoFinanceiroHandler _resumoHandler;
    private readonly ObterReceitaPrevistaHandler _receitaPrevistaHandler;
    private readonly ObterCarteiraVencidaHandler _carteiraVencidaHandler;
    private readonly ObterTaxaRecuperacaoHandler _taxaRecuperacaoHandler;
    private readonly ObterReguaContratoHandler _reguaHandler;
    private readonly ListarInadimplenciaHandler _inadimplenciaHandler;
    private readonly ListarSugestoesCancelamentoHandler _sugestoesCancelamentoHandler;
    private readonly ListarElegiveisMigracaoHandler _elegiveisMigracaoHandler;
    private readonly AplicarMigracaoPeriodicidadeHandler _aplicarMigracaoHandler;
    private readonly CancelarMigracaoPendenteHandler _cancelarMigracaoHandler;
    private readonly ConfirmarEstagioHandler _confirmarEstagioHandler;
    private readonly ReverterConfirmacaoHandler _reverterConfirmacaoHandler;
    private readonly RenegociarTituloHandler _renegociarTituloHandler;
    private readonly AtualizarAvisosClienteFinalHandler _avisosClienteFinalHandler;
    private readonly ListarFaturasHandler _listarFaturasHandler;
    private readonly BuscarFaturaHandler _buscarFaturaHandler;
    private readonly EmitirFaturaTituloHandler _emitirFaturaHandler;
    private readonly BaixarFaturaPdfHandler _baixarFaturaPdfHandler;
    private readonly ReenviarFaturaEmailHandler _reenviarFaturaHandler;
    private readonly RegistrarReferenciaFiscalFaturaHandler _referenciaFiscalHandler;
    private readonly ObterProvedorPixHandler _provedorPixHandler;
    private readonly SalvarCredencialProvedorHandler _salvarCredencialHandler;
    private readonly RemoverCredencialProvedorHandler _removerCredencialHandler;
    private readonly TestarCredencialProvedorHandler _testarCredencialHandler;
    private readonly TrocarAmbienteProvedorHandler _trocarAmbienteHandler;
    private readonly ConferenciaProvedorService _conferenciaProvedor;
    private readonly ListarConciliacaoHandler _listarConciliacaoHandler;
    private readonly ResolverConciliacaoHandler _resolverConciliacaoHandler;
    private readonly ICurrentUser _currentUser;

    public FinanceiroController(
        ObterStatusFinanceiroHandler statusHandler,
        ListarLicencasDisponiveisHandler licencasHandler,
        ListarContratosHandler listarHandler,
        CriarContratoHandler criarHandler,
        BuscarContratoPorIdHandler buscarHandler,
        ListarTrilhaContratoHandler trilhaHandler,
        GerarProximoTituloHandler gerarTituloHandler,
        ListarTitulosHandler listarTitulosHandler,
        ListarTitulosContratoHandler titulosContratoHandler,
        RegistrarBaixaHandler registrarBaixaHandler,
        EstornarBaixaHandler estornarBaixaHandler,
        ListarBaixasTituloHandler baixasTituloHandler,
        AlterarQuantidadeHandler quantidadeHandler,
        ObterResumoFinanceiroHandler resumoHandler,
        ObterReceitaPrevistaHandler receitaPrevistaHandler,
        ObterCarteiraVencidaHandler carteiraVencidaHandler,
        ObterTaxaRecuperacaoHandler taxaRecuperacaoHandler,
        ObterReguaContratoHandler reguaHandler,
        ListarInadimplenciaHandler inadimplenciaHandler,
        ListarSugestoesCancelamentoHandler sugestoesCancelamentoHandler,
        ListarElegiveisMigracaoHandler elegiveisMigracaoHandler,
        AplicarMigracaoPeriodicidadeHandler aplicarMigracaoHandler,
        CancelarMigracaoPendenteHandler cancelarMigracaoHandler,
        ConfirmarEstagioHandler confirmarEstagioHandler,
        ReverterConfirmacaoHandler reverterConfirmacaoHandler,
        RenegociarTituloHandler renegociarTituloHandler,
        AtualizarAvisosClienteFinalHandler avisosClienteFinalHandler,
        ListarFaturasHandler listarFaturasHandler,
        BuscarFaturaHandler buscarFaturaHandler,
        EmitirFaturaTituloHandler emitirFaturaHandler,
        BaixarFaturaPdfHandler baixarFaturaPdfHandler,
        ReenviarFaturaEmailHandler reenviarFaturaHandler,
        RegistrarReferenciaFiscalFaturaHandler referenciaFiscalHandler,
        ObterProvedorPixHandler provedorPixHandler,
        SalvarCredencialProvedorHandler salvarCredencialHandler,
        RemoverCredencialProvedorHandler removerCredencialHandler,
        TestarCredencialProvedorHandler testarCredencialHandler,
        TrocarAmbienteProvedorHandler trocarAmbienteHandler,
        ConferenciaProvedorService conferenciaProvedor,
        ListarConciliacaoHandler listarConciliacaoHandler,
        ResolverConciliacaoHandler resolverConciliacaoHandler,
        ICurrentUser currentUser)
    {
        _statusHandler  = statusHandler;
        _licencasHandler = licencasHandler;
        _listarHandler  = listarHandler;
        _criarHandler   = criarHandler;
        _buscarHandler  = buscarHandler;
        _trilhaHandler  = trilhaHandler;
        _gerarTituloHandler = gerarTituloHandler;
        _listarTitulosHandler = listarTitulosHandler;
        _titulosContratoHandler = titulosContratoHandler;
        _registrarBaixaHandler = registrarBaixaHandler;
        _estornarBaixaHandler = estornarBaixaHandler;
        _baixasTituloHandler = baixasTituloHandler;
        _quantidadeHandler = quantidadeHandler;
        _resumoHandler = resumoHandler;
        _receitaPrevistaHandler = receitaPrevistaHandler;
        _carteiraVencidaHandler = carteiraVencidaHandler;
        _taxaRecuperacaoHandler = taxaRecuperacaoHandler;
        _reguaHandler = reguaHandler;
        _inadimplenciaHandler = inadimplenciaHandler;
        _sugestoesCancelamentoHandler = sugestoesCancelamentoHandler;
        _elegiveisMigracaoHandler = elegiveisMigracaoHandler;
        _aplicarMigracaoHandler = aplicarMigracaoHandler;
        _cancelarMigracaoHandler = cancelarMigracaoHandler;
        _confirmarEstagioHandler = confirmarEstagioHandler;
        _reverterConfirmacaoHandler = reverterConfirmacaoHandler;
        _renegociarTituloHandler = renegociarTituloHandler;
        _avisosClienteFinalHandler = avisosClienteFinalHandler;
        _listarFaturasHandler = listarFaturasHandler;
        _buscarFaturaHandler = buscarFaturaHandler;
        _emitirFaturaHandler = emitirFaturaHandler;
        _baixarFaturaPdfHandler = baixarFaturaPdfHandler;
        _reenviarFaturaHandler = reenviarFaturaHandler;
        _referenciaFiscalHandler = referenciaFiscalHandler;
        _provedorPixHandler = provedorPixHandler;
        _salvarCredencialHandler = salvarCredencialHandler;
        _removerCredencialHandler = removerCredencialHandler;
        _testarCredencialHandler = testarCredencialHandler;
        _trocarAmbienteHandler = trocarAmbienteHandler;
        _conferenciaProvedor = conferenciaProvedor;
        _listarConciliacaoHandler = listarConciliacaoHandler;
        _resolverConciliacaoHandler = resolverConciliacaoHandler;
        _currentUser    = currentUser;
    }

    /// <summary>Flag do módulo + sugestões de régua para o cadastro.</summary>
    [HttpGet("status")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var resultado = await _statusHandler.HandleAsync(_currentUser.IdCliente, ct);
        return Ok(resultado);
    }

    /// <summary>Licenças do vendedor ainda sem contrato (decisão D1).</summary>
    [HttpGet("licencas-disponiveis")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> LicencasDisponiveis(CancellationToken ct)
    {
        var resultado = await _licencasHandler.HandleAsync(_currentUser.IdCliente, ct);
        return resultado switch
        {
            ListarLicencasDisponiveisResult.Sucesso s => Ok(s.Itens),
            _ => NotFound(),
        };
    }

    [HttpGet("contratos")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ListarContratos(
        [FromQuery] string? status,
        [FromQuery] string? clienteFinal,
        [FromQuery] string? periodicidade,
        [FromQuery] int pagina = 1,
        [FromQuery] int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var resultado = await _listarHandler.HandleAsync(
            new ListarContratosQuery
            {
                IdCliente = _currentUser.IdCliente,
                Status = status,
                ClienteFinal = clienteFinal,
                Periodicidade = periodicidade,
                Pagina = pagina,
                TamanhoPagina = tamanhoPagina,
            }, ct);
        return resultado switch
        {
            ListarContratosResult.Sucesso s => Ok(s.Pagina),
            _ => NotFound(),
        };
    }

    [HttpPost("contratos")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> CriarContrato(
        [FromBody] CriarContratoRequest request, CancellationToken ct)
    {
        // IdCliente/IdUsuario sempre do JWT — nunca do body. O valor
        // total também não vem do body: é calculado no servidor (D4).
        var resultado = await _criarHandler.HandleAsync(
            new CriarContratoCommand(
                _currentUser.IdCliente,
                _currentUser.Id,
                request.LicencaId,
                request.Tipo,
                request.Periodicidade,
                request.DataInicio,
                request.DiaVencimento,
                request.PeriodoTesteDias,
                request.TipoContagem,
                request.QuantidadeContratada,
                request.PrecoUnitarioCentavos,
                request.DescontoPercentual,
                request.NumeroParcelas,
                request.ReferenciaFiscal,
                request.GerarPrimeiroTituloAutomatico,
                request.PoliticaPosQuitacao,
                request.RegraAmpliacao,
                request.RegraTransferencia,
                request.PoliticaDevolucao,
                request.Regua is null
                    ? null
                    : new ReguaEscolha(
                        request.Regua.DiasCarencia,
                        request.Regua.DiasAteRestrito,
                        request.Regua.DiasAteSuspensao,
                        request.Regua.PrazoXDias,
                        request.Regua.DiasAteCancelamento,
                        request.Regua.MultaPercentual,
                        request.Regua.JurosMensalPercentual),
                request.ModoAplicacaoEstagios,
                request.AdiarEfeitoFimSemana,
                request.AntecedenciaGeracaoDias), ct);

        return resultado switch
        {
            CriarContratoResult.Sucesso s => CreatedAtAction(
                nameof(BuscarContrato), new { id = s.Contrato.Id }, s.Contrato),
            CriarContratoResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            CriarContratoResult.LicencaJaVinculada =>
                Conflict(new { Erro = "Licença já possui contrato vinculado. Um contrato por licença, para sempre." }),
            CriarContratoResult.LicencaNaoEncontrada => NotFound(),
            _ => NotFound(), // ModuloInativo: indisponível, sem vazar dado
        };
    }

    [HttpGet("contratos/{id:guid}")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> BuscarContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _buscarHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            BuscarContratoResult.Sucesso s => Ok(s.Contrato),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Régua de inadimplência do contrato (tarefa 2.1): estágio
    /// 0 a 5 calculado na leitura dos títulos abertos e dos
    /// prazos vigentes, com próximo marco. Flag desligada ou
    /// contrato de outro vendedor: 404, sem vazar dado.
    /// </summary>
    [HttpGet("contratos/{id:guid}/regua")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ReguaContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _reguaHandler.HandleAsync(
            _currentUser.IdCliente, id, null, ct);
        return resultado switch
        {
            ObterReguaResult.Sucesso s => Ok(s.Regua),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Lista de inadimplência do vendedor (tarefa 2.6):
    /// contratos em estágio calculado maior ou igual a 1, do
    /// mais grave ao mais leve, com calculado/aplicado, devido
    /// com encargos e aguardando confirmação. Flag desligada:
    /// 404, sem vazar dado.
    /// </summary>
    [HttpGet("inadimplencia")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> Inadimplencia(CancellationToken ct)
    {
        var resultado = await _inadimplenciaHandler.HandleAsync(
            _currentUser.IdCliente, null, ct);
        return resultado switch
        {
            ListarInadimplenciaResult.Sucesso s => Ok(s.Itens),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Sugestões de cancelamento do vendedor (Fase 5,
    /// tarefa 5.5, decisão H5): contratos cujo título
    /// aberto mais antigo com saldo cruzou o prazo de
    /// cancelamento (padrão de 90 dias de atraso),
    /// continua suspenso no máximo e aguarda a decisão
    /// humana — nenhum job cancela contrato. Cancelar
    /// segue pelo endpoint de confirmação de estágio,
    /// com clique e motivo do AdministradorCliente.
    /// Leitor consulta (D7); flag desligada: 404, sem
    /// vazar dado.
    /// </summary>
    [HttpGet("sugestoes-cancelamento")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> SugestoesCancelamento(
        CancellationToken ct)
    {
        var resultado = await _sugestoesCancelamentoHandler
            .HandleAsync(_currentUser.IdCliente, null, ct);
        return resultado switch
        {
            ListarSugestoesCancelamentoResult.Sucesso s =>
                Ok(s.Itens),
            _ => NotFound(), // ModuloInativo, sem vazar dado
        };
    }

    /// <summary>
    /// Elegíveis à migração de periodicidade (Fase 5,
    /// tarefa 5.6, decisão H7, leitura A5): mensais
    /// ativos, em dia, com pelo menos um período pago
    /// e fora do teste, dos dados reais da carteira,
    /// com os valores que a troca envolveria.
    /// incluirInelegiveis mostra também quem não é
    /// elegível, com os motivos, para o vendedor
    /// incluir ou excluir contratos da seleção antes
    /// de aplicar. Leitor consulta (D7); flag
    /// desligada: 404, sem vazar dado. A plataforma
    /// não envia campanha — quem comunica a oferta é
    /// o vendedor.
    /// </summary>
    [HttpGet("migracao-periodicidade/elegiveis")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ElegiveisMigracao(
        [FromQuery] bool incluirInelegiveis,
        CancellationToken ct)
    {
        var resultado = await _elegiveisMigracaoHandler
            .HandleAsync(
                _currentUser.IdCliente, incluirInelegiveis,
                null, ct);
        return resultado switch
        {
            ListarElegiveisMigracaoResult.Sucesso s =>
                Ok(s.Itens),
            _ => NotFound(), // ModuloInativo, sem vazar dado
        };
    }

    /// <summary>
    /// Registra a troca de periodicidade do contrato
    /// (tarefa 5.6, H7): periodicidade destino, novo
    /// preço unitário mensal e desconto definidos pelo
    /// vendedor — o desconto vira o novo preço no
    /// próprio contrato, com trilha (A6). Vale só do
    /// período seguinte: título já gerado não muda e a
    /// troca entra quando o próximo título é gerado.
    /// OperadorCliente, como alterar quantidade; flag
    /// desligada ou contrato de outro vendedor: 404.
    /// </summary>
    [HttpPost("contratos/{id:guid}/migracao-periodicidade")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> AplicarMigracao(
        Guid id,
        [FromBody] AplicarMigracaoPeriodicidadeRequest request,
        CancellationToken ct)
    {
        var resultado = await _aplicarMigracaoHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id, id,
                request.PeriodicidadeDestino,
                request.PrecoUnitarioNovoCentavos,
                request.DescontoNovoPercentual, null, ct);
        return resultado switch
        {
            AplicarMigracaoPeriodicidadeResult.Sucesso s =>
                Ok(s.Resultado),
            AplicarMigracaoPeriodicidadeResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Cancela a troca de periodicidade ainda pendente
    /// (tarefa 5.6): antes do próximo título nascer,
    /// desfaz o registro sem tocar no contrato
    /// vigente. OperadorCliente; flag desligada ou
    /// contrato de outro vendedor: 404.
    /// </summary>
    [HttpPost(
        "contratos/{id:guid}/migracao-periodicidade/cancelar-pendente")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> CancelarMigracaoPendente(
        Guid id, CancellationToken ct)
    {
        var resultado = await _cancelarMigracaoHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id, id,
                ct);
        return resultado switch
        {
            CancelarMigracaoPendenteResult.Sucesso =>
                Ok(new { ContratoId = id }),
            CancelarMigracaoPendenteResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Confirma o estágio duro calculado (tarefa 2.6, decisões
    /// E1/E2/E5), com motivo obrigatório: no modo manual é o
    /// clique que faz o efeito valer; o cancelamento (5) sempre
    /// pede confirmação e é só do AdministradorCliente, porque
    /// não tem reativação simples. Restrito/suspenso:
    /// OperadorCliente, como manda a spec (seção 4.5).
    /// </summary>
    [HttpPost("contratos/{id:guid}/regua/confirmar-estagio")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> ConfirmarEstagio(
        Guid id, [FromBody] ConfirmarEstagioRequest request,
        CancellationToken ct)
    {
        if (request.Estagio >= 5
            && User?.IsInRole("AdministradorCliente") != true
            && User?.IsInRole("AdministradorPlataforma") != true)
        {
            return Forbid();
        }
        var resultado = await _confirmarEstagioHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id,
            request.Estagio, request.Motivo, null, ct);
        return resultado switch
        {
            ConfirmarEstagioResult.Sucesso s => Ok(s.Regua),
            ConfirmarEstagioResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Reverte a confirmação ativa sem baixa (tarefa 2.6): só
    /// AdministradorCliente, com motivo obrigatório. O estágio
    /// calculado continua exibido, aguardando nova confirmação;
    /// cancelamento confirmado não reverte.
    /// </summary>
    [HttpPost("contratos/{id:guid}/regua/reverter-confirmacao")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> ReverterConfirmacao(
        Guid id, [FromBody] ReverterConfirmacaoRequest request,
        CancellationToken ct)
    {
        var resultado = await _reverterConfirmacaoHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id,
            request.Motivo, null, ct);
        return resultado switch
        {
            ConfirmarEstagioResult.Sucesso s => Ok(s.Regua),
            ConfirmarEstagioResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Gera o próximo título do contrato (decisão D3): um período
    /// por vez, vencimento escolhido pelo vendedor no corpo
    /// (nulo = sugestão do sistema).
    /// </summary>
    [HttpPost("contratos/{id:guid}/titulos/gerar-proximo")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> GerarProximoTitulo(
        Guid id, [FromBody] GerarProximoTituloRequest? request,
        CancellationToken ct)
    {
        var resultado = await _gerarTituloHandler.HandleAsync(
            new GerarProximoTituloCommand(
                _currentUser.IdCliente, _currentUser.Id, id,
                request?.Vencimento), ct);
        return resultado switch
        {
            GerarProximoTituloResult.Sucesso s => Ok(s.Titulos),
            GerarProximoTituloResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            GerarProximoTituloResult.JaGerado =>
                Conflict(new { Erro = "Título deste período já foi gerado." }),
            _ => NotFound(), // NaoEncontrado ou ModuloInativo, sem vazar
        };
    }

    /// <summary>Títulos do contrato, em ordem de número.</summary>
    [HttpGet("contratos/{id:guid}/titulos")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> TitulosDoContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _titulosContratoHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            ListarTitulosContratoResult.Sucesso s => Ok(s.Titulos),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Títulos do vendedor com situação exibida (a_vencer/vencido
    /// calculados da data) e saldo em aberto.
    /// </summary>
    [HttpGet("titulos")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ListarTitulos(
        [FromQuery] string? situacao,
        [FromQuery] string? clienteFinal,
        [FromQuery] Guid? contratoId,
        [FromQuery] DateTime? vencimentoDe = null,
        [FromQuery] DateTime? vencimentoAte = null,
        [FromQuery] int pagina = 1,
        [FromQuery] int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var resultado = await _listarTitulosHandler.HandleAsync(
            new ListarTitulosQuery
            {
                IdCliente = _currentUser.IdCliente,
                Situacao = situacao,
                ClienteFinal = clienteFinal,
                ContratoId = contratoId,
                VencimentoDe = vencimentoDe,
                VencimentoAte = vencimentoAte,
                Pagina = pagina,
                TamanhoPagina = tamanhoPagina,
            }, ct);
        return resultado switch
        {
            ListarTitulosResult.Sucesso s => Ok(s.Pagina),
            ListarTitulosResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }


    /// <summary>
    /// Baixa manual do título (tarefa 1.4, decisão D5): data
    /// retroativa pode, futura não; parcial só abate o saldo;
    /// quitação estende a vigência em um período.
    /// </summary>
    [HttpPost("titulos/{id:guid}/baixas")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> RegistrarBaixa(
        Guid id, [FromBody] RegistrarBaixaRequest request,
        CancellationToken ct)
    {
        var resultado = await _registrarBaixaHandler.HandleAsync(
            new RegistrarBaixaCommand(
                _currentUser.IdCliente, _currentUser.Id, id,
                request.DataBaixa, request.ValorCentavos,
                request.FormaRecebimento, request.Observacao), ct);
        return resultado switch
        {
            RegistrarBaixaResult.Sucesso s => Ok(s.Resultado),
            RegistrarBaixaResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(), // NaoEncontrado ou ModuloInativo, sem vazar
        };
    }

    /// <summary>
    /// Renegociação do título (tarefa 2.7, decisão E4):
    /// OperadorCliente registra novo vencimento, parcelamento
    /// do atrasado ou junção com o período seguinte; o original
    /// fica renegociado, o estágio volta ao normal no registro
    /// e a vigência só anda na quitação do acordo. Encargos
    /// incorporados por padrão, perdão com motivo na trilha.
    /// Flag desligada ou título de outro vendedor: 404.
    /// </summary>
    [HttpPost("titulos/{id:guid}/renegociar")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> RenegociarTitulo(
        Guid id, [FromBody] RenegociarTituloRequest request,
        CancellationToken ct)
    {
        var resultado = await _renegociarTituloHandler.HandleAsync(
            new RenegociarTituloCommand(
                _currentUser.IdCliente, _currentUser.Id, id,
                request.Forma, request.Vencimento,
                request.NumeroParcelas,
                request.ValorPerdoadoCentavos,
                request.MotivoPerdao), null, ct);
        return resultado switch
        {
            RenegociarTituloResult.Sucesso s => Ok(s.Resultado),
            RenegociarTituloResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(), // NaoEncontrado ou ModuloInativo, sem vazar
        };
    }

    /// <summary>Histórico de baixas e estornos do título.</summary>
    [HttpGet("titulos/{id:guid}/baixas")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> BaixasDoTitulo(
        Guid id, CancellationToken ct)
    {
        var resultado = await _baixasTituloHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            ListarBaixasTituloResult.Sucesso s => Ok(s.Baixas),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Estorno de baixa (decisão D5): só AdministradorCliente, com
    /// motivo obrigatório; recalcula a vigência dos quitados.
    /// </summary>
    [HttpPost("baixas/{id:guid}/estorno")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> EstornarBaixa(
        Guid id, [FromBody] EstornarBaixaRequest request,
        CancellationToken ct)
    {
        var resultado = await _estornarBaixaHandler.HandleAsync(
            new EstornarBaixaCommand(
                _currentUser.IdCliente, _currentUser.Id, id,
                request.Motivo), ct);
        return resultado switch
        {
            EstornarBaixaResult.Sucesso s => Ok(s.Resultado),
            EstornarBaixaResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Ampliação/redução de quantidade (tarefa 1.5, decisões
    /// 0.3/D6): ampliação libera o uso na hora e a cobrança segue
    /// a regra gravada no contrato (A2 próximo título ou A1
    /// pro-rata); redução só vale do período seguinte, registrada
    /// como pendente até o próximo título.
    /// </summary>
    [HttpPost("contratos/{id:guid}/quantidade")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> AlterarQuantidade(
        Guid id, [FromBody] AlterarQuantidadeRequest request,
        CancellationToken ct)
    {
        var resultado = await _quantidadeHandler.HandleAsync(
            new AlterarQuantidadeCommand(
                _currentUser.IdCliente, _currentUser.Id, id,
                request.QuantidadeNova, request.Data, request.Motivo,
                request.VencimentoTitulo), ct);
        return resultado switch
        {
            AlterarQuantidadeResult.Sucesso s => Ok(s.Resultado),
            AlterarQuantidadeResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            AlterarQuantidadeResult.Conflito =>
                Conflict(new { Erro = "Título de ampliação já gerado para este período." }),
            _ => NotFound(), // NaoEncontrado ou ModuloInativo, sem vazar
        };
    }

    /// <summary>
    /// Resumo do vendedor (tarefa 1.6): previsão simples de
    /// entradas — vencidos, próximos 30 dias e mês seguinte —
    /// calculada dos títulos em aberto. Leitor consulta (D7).
    /// </summary>
    [HttpGet("resumo")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> Resumo(CancellationToken ct)
    {
        var resultado = await _resumoHandler.HandleAsync(
            _currentUser.IdCliente, ct);
        return resultado switch
        {
            ObterResumoResult.Sucesso s => Ok(s.Resumo),
            _ => NotFound(), // ModuloInativo, sem vazar dado
        };
    }

    /// <summary>
    /// Receita prevista do vendedor (Fase 5, tarefa
    /// 5.1, decisão H1): 12 meses a partir do mês
    /// corrente, previsto (projeção das renovações dos
    /// contratos ativos e pagantes) e já faturado
    /// (títulos reais com vencimento no mês) em colunas
    /// separadas, quebrado por periodicidade e tipo de
    /// contagem (assentos/instalações). Crédito
    /// pendente vai separado, fora do previsto (A3).
    /// Leitor consulta (D7); flag desligada: 404, sem
    /// vazar dado.
    /// </summary>
    [HttpGet("receita-prevista")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ReceitaPrevista(
        CancellationToken ct)
    {
        var resultado = await _receitaPrevistaHandler.HandleAsync(
            _currentUser.IdCliente, null, ct);
        return resultado switch
        {
            ObterReceitaPrevistaResult.Sucesso s => Ok(s.Receita),
            _ => NotFound(), // ModuloInativo, sem vazar dado
        };
    }

    /// <summary>
    /// Carteira vencida do vendedor (Fase 5, tarefa
    /// 5.2, decisão H4): faixas de atraso de 1 a 15, 16
    /// a 30, 31 a 60 e mais de 60 dias somando o saldo
    /// de principal que falta (baixa parcial já abateu),
    /// a mesma carteira agrupada pelo estágio calculado
    /// da régua, cada agrupamento listando os contratos
    /// com saldo, dias e estágio. O total das faixas é o
    /// total vencido do Resumo da Fase 1, da mesma fonte;
    /// multa/juros abertos vão separados. Leitor
    /// consulta (D7); flag desligada: 404, sem vazar
    /// dado.
    /// </summary>
    [HttpGet("carteira-vencida")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> CarteiraVencida(
        CancellationToken ct)
    {
        var resultado = await _carteiraVencidaHandler.HandleAsync(
            _currentUser.IdCliente, null, ct);
        return resultado switch
        {
            ObterCarteiraVencidaResult.Sucesso s => Ok(s.Carteira),
            _ => NotFound(), // ModuloInativo, sem vazar dado
        };
    }

    /// <summary>
    /// Taxa de recuperação e renovações do vendedor
    /// (Fase 5, tarefa 5.3, decisões H3 e H6): dos
    /// títulos que venceram em cada um dos últimos 6
    /// meses, quanto baixou por inteiro ou renegociou
    /// em até 30 dias de cada vencimento — por valor e
    /// por quantidade, mês ainda aberto marcado "em
    /// apuração" (A4) — e os contratos que renovam nos
    /// próximos 60 dias, ordenados por data, anuais em
    /// destaque e suspenso marcado. Leitor consulta
    /// (D7); flag desligada: 404, sem vazar dado.
    /// </summary>
    [HttpGet("taxa-recuperacao")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> TaxaRecuperacao(
        CancellationToken ct)
    {
        var resultado = await _taxaRecuperacaoHandler.HandleAsync(
            _currentUser.IdCliente, null, ct);
        return resultado switch
        {
            ObterTaxaRecuperacaoResult.Sucesso s => Ok(s.Painel),
            _ => NotFound(), // ModuloInativo, sem vazar dado
        };
    }

    [HttpGet("contratos/{id:guid}/trilha")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> TrilhaContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _trilhaHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            ListarTrilhaResult.Sucesso s => Ok(s.Eventos),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Corrige o e-mail de cobrança e/ou registra o
    /// opt-out de avisos automáticos do cliente final do
    /// contrato (tarefa 3.3, decisão F3/LGPD).
    /// OperadorCliente; flag desligada ou contrato de
    /// outro vendedor: 404, sem vazar dado.
    /// </summary>
    [HttpPut("contratos/{id:guid}/avisos-cliente-final")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> AtualizarAvisosClienteFinal(
        Guid id,
        [FromBody] AtualizarAvisosClienteFinalRequest request,
        CancellationToken ct)
    {
        var resultado = await _avisosClienteFinalHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id,
            request.EmailCobranca, request.AvisosOptOut, ct);
        return resultado switch
        {
            AtualizarAvisosClienteFinalResult.Sucesso s => Ok(s.Avisos),
            AtualizarAvisosClienteFinalResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Faturas do vendedor (tarefa 3.4): fotografia da
    /// emissão com status derivado (a_vencer, vencida,
    /// paga, renegociada, cancelada). Leitor consulta;
    /// flag desligada: 404, sem vazar dado.
    /// </summary>
    [HttpGet("faturas")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ListarFaturas(
        [FromQuery] string? status,
        [FromQuery] string? clienteFinal,
        [FromQuery] Guid? contratoId,
        [FromQuery] int pagina = 1,
        [FromQuery] int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var resultado = await _listarFaturasHandler.HandleAsync(
            _currentUser.IdCliente, status, clienteFinal,
            contratoId, pagina, tamanhoPagina, ct);
        return resultado switch
        {
            ListarFaturasResult.Sucesso s => Ok(s.Pagina),
            ListarFaturasResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Detalhe da fatura com a cadeia original →
    /// substituta (tarefa 3.4, spec 4.2). Fatura de outro
    /// vendedor ou flag desligada: 404.
    /// </summary>
    [HttpGet("faturas/{id:guid}")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> BuscarFatura(
        Guid id, CancellationToken ct)
    {
        var resultado = await _buscarFaturaHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            BuscarFaturaResult.Sucesso s => Ok(s.Fatura),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Emite sob demanda a fatura de título anterior à
    /// Fase 3 (decisão F5), uma a uma. Título que já tem
    /// fatura devolve a existente, sem duplicar.
    /// OperadorCliente; flag desligada ou título de outro
    /// vendedor: 404, sem vazar dado.
    /// </summary>
    [HttpPost("titulos/{id:guid}/fatura/emitir")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> EmitirFaturaTitulo(
        Guid id, CancellationToken ct)
    {
        var resultado = await _emitirFaturaHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id, ct);
        return resultado switch
        {
            EmitirFaturaResult.Sucesso s => Ok(s.Fatura),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// PDF da fatura gerado na hora a partir da
    /// fotografia da emissão (tarefa 3.5, decisões
    /// F4/F6), para o vendedor enviar pelos canais
    /// dele (ex.: WhatsApp). Leitor baixa (consulta,
    /// D7); flag desligada ou fatura de outro
    /// vendedor: 404, sem vazar dado. Nenhum link
    /// público: a entrega é o arquivo.
    /// </summary>
    [HttpGet("faturas/{id:guid}/pdf")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> BaixarFaturaPdf(
        Guid id, CancellationToken ct)
    {
        var resultado = await _baixarFaturaPdfHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id, ct);
        return resultado switch
        {
            BaixarFaturaPdfResult.Sucesso s => File(
                s.Documento.Conteudo, "application/pdf",
                s.Documento.NomeArquivo),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Reenvio manual da fatura em PDF por e-mail
    /// (tarefa 3.5, decisões F3/F4), com o PDF
    /// anexado e registro na trilha — inclusive
    /// depois de falha ou opt-out do aviso automático
    /// (o marco automático não repete em loop, F7).
    /// OperadorCliente; flag desligada ou fatura de
    /// outro vendedor: 404; sem e-mail do cliente
    /// final: 422; falha de envio: 502 com o motivo,
    /// já registrado na trilha.
    /// </summary>
    [HttpPost("faturas/{id:guid}/reenviar")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> ReenviarFatura(
        Guid id, CancellationToken ct)
    {
        var resultado = await _reenviarFaturaHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id, ct);
        return resultado switch
        {
            ReenviarFaturaResult.Sucesso s => Ok(new
            {
                s.FaturaNumero,
                s.Destinatario,
            }),
            ReenviarFaturaResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            ReenviarFaturaResult.Falhou f =>
                StatusCode(502, new { Erros = f.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Referência do documento fiscal do vendedor na
    /// fatura (tarefa 3.6, issue #295): tipo
    /// (NF-e/NFS-e/recibo) + número/chave do documento
    /// emitido no sistema do vendedor — a fatura é
    /// documento de cobrança, não nota fiscal. Os dois
    /// vazios limpam a referência; um só, ou texto
    /// longo demais: 422. OperadorCliente; flag
    /// desligada ou fatura de outro vendedor: 404, sem
    /// vazar dado. Registro, correção e limpeza gravam
    /// trilha com quem/quando.
    /// </summary>
    [HttpPut("faturas/{id:guid}/referencia-fiscal")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> RegistrarReferenciaFiscal(
        Guid id,
        [FromBody] RegistrarReferenciaFiscalRequest request,
        CancellationToken ct)
    {
        var resultado = await _referenciaFiscalHandler.HandleAsync(
            _currentUser.IdCliente, _currentUser.Id, id,
            request.Tipo, request.Numero, ct);
        return resultado switch
        {
            RegistrarReferenciaFiscalResult.Sucesso s =>
                Ok(s.Fatura),
            RegistrarReferenciaFiscalResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Estado do provedor Pix do vendedor (tarefa 4.2,
    /// G3/G7): ambiente ativo, credencial configurada
    /// em cada ambiente e URL do webhook para cadastrar
    /// no painel do provedor — nenhum valor de
    /// credencial. Só AdministradorCliente; flag
    /// desligada: 404, sem vazar dado.
    /// </summary>
    [HttpGet("provedor-pix")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> ProvedorPix(
        CancellationToken ct)
    {
        var resultado = await _provedorPixHandler.HandleAsync(
            _currentUser.IdCliente, ct);
        return resultado switch
        {
            ObterProvedorPixResult.Sucesso s =>
                Ok(RespostaProvedorPix(s.Status)),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Salva (ou substitui) a credencial colada pelo
    /// vendedor num ambiente, com teste de conexão na
    /// hora (G3). A resposta traz só o estado e o
    /// resultado do teste — o valor nunca volta.
    /// </summary>
    [HttpPut("provedor-pix/credenciais/{ambiente}")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> SalvarCredencialProvedor(
        string ambiente,
        [FromBody] SalvarCredencialProvedorRequest request,
        CancellationToken ct)
    {
        if (!AmbienteProvedorTexto.TentarParse(
                ambiente, out var ambienteProvedor))
            return AmbienteInvalido();

        var resultado = await _salvarCredencialHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id,
                ambienteProvedor, request.AccessToken,
                request.SegredoWebhook, ct);
        return resultado switch
        {
            SalvarCredencialProvedorResult.Sucesso s =>
                Ok(new CredencialProvedorResponse(
                    RespostaProvedorPix(s.Status),
                    s.ConexaoTestada, s.ErroConexao)),
            SalvarCredencialProvedorResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Remove a credencial de um ambiente. Sem
    /// credencial ativa, a fatura sai sem Pix e a
    /// baixa volta a ser manual.
    /// </summary>
    [HttpDelete("provedor-pix/credenciais/{ambiente}")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> RemoverCredencialProvedor(
        string ambiente, CancellationToken ct)
    {
        if (!AmbienteProvedorTexto.TentarParse(
                ambiente, out var ambienteProvedor))
            return AmbienteInvalido();

        var resultado = await _removerCredencialHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id,
                ambienteProvedor, ct);
        return resultado switch
        {
            RemoverCredencialProvedorResult.Sucesso s =>
                Ok(RespostaProvedorPix(s.Status)),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Testa de novo a credencial cadastrada, sem
    /// colar o valor outra vez. Sucesso marca a
    /// conexão testada que libera produção (G7).
    /// </summary>
    [HttpPost("provedor-pix/credenciais/{ambiente}/testar")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> TestarCredencialProvedor(
        string ambiente, CancellationToken ct)
    {
        if (!AmbienteProvedorTexto.TentarParse(
                ambiente, out var ambienteProvedor))
            return AmbienteInvalido();

        var resultado = await _testarCredencialHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id,
                ambienteProvedor, ct);
        return resultado switch
        {
            TestarCredencialProvedorResult.Sucesso s =>
                Ok(new CredencialProvedorResponse(
                    RespostaProvedorPix(s.Status),
                    s.ConexaoTestada, s.ErroConexao)),
            TestarCredencialProvedorResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Troca o ambiente ativo (um só, G7). Produção só
    /// com credencial de produção testada com sucesso.
    /// </summary>
    [HttpPut("provedor-pix/ambiente")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> TrocarAmbienteProvedor(
        [FromBody] TrocarAmbienteProvedorRequest request,
        CancellationToken ct)
    {
        if (!AmbienteProvedorTexto.TentarParse(
                request.Ambiente, out var ambienteProvedor))
            return AmbienteInvalido();

        var resultado = await _trocarAmbienteHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id,
                ambienteProvedor, ct);
        return resultado switch
        {
            TrocarAmbienteProvedorResult.Sucesso s =>
                Ok(RespostaProvedorPix(s.Status)),
            TrocarAmbienteProvedorResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Botão "consultar agora" (tarefa 4.6, decisão
    /// G4): força a consulta da cobrança Pix da fatura
    /// no provedor e concilia na hora pela mesma
    /// rotina do webhook e da conferência diária —
    /// pagamento confirmado baixa, divergência vai
    /// para a fila, estorno reverte (G5/G6).
    /// OperadorCliente (é quem dá baixa, D7); flag
    /// desligada, fatura de outro vendedor ou sem
    /// cobrança Pix: 404, sem vazar dado. Falha do
    /// provedor: 502 traduzido, nenhum estado muda.
    /// </summary>
    [HttpPost("faturas/{id:guid}/pix/consultar")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> ConsultarPixFatura(
        Guid id, CancellationToken ct)
    {
        var resultado = await _conferenciaProvedor
            .ConsultarAgoraAsync(
                _currentUser.IdCliente, _currentUser.Id,
                id, ct);
        return resultado switch
        {
            ConsultarCobrancaPixResult.Sucesso s =>
                Ok(new ConsultaPixFaturaResponse(
                    s.EstadoCobranca, s.Resultado,
                    s.Descricao)),
            ConsultarCobrancaPixResult.Falhou f =>
                StatusCode(
                    StatusCodes.Status502BadGateway,
                    new { Erros = new[] { f.Erro } }),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Fila de conciliação manual (tarefa 4.7,
    /// decisões G5/G6): divergências que a baixa
    /// automática não resolveu, cada uma com as ações
    /// possíveis. estado=pendente (padrão) lista quem
    /// espera ação; resolvida lista o histórico,
    /// incluindo o estorno já revertido
    /// automaticamente; todas lista tudo. Leitor
    /// consulta; flag desligada: 404, sem vazar dado.
    /// </summary>
    [HttpGet("conciliacao")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ListarConciliacao(
        [FromQuery] string? estado, CancellationToken ct)
    {
        var resultado = await _listarConciliacaoHandler
            .HandleAsync(_currentUser.IdCliente, estado, ct);
        return resultado switch
        {
            ListarConciliacaoResult.Sucesso s => Ok(s.Itens),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Resolve um item da fila (tarefa 4.7, critério
    /// da issue #302): vincular ao título certo,
    /// baixar parcial mantendo o saldo (não estende a
    /// vigência até quitar), virar crédito para o
    /// título seguinte do contrato, devolver
    /// (registro — quem devolve é o vendedor, na conta
    /// dele; a plataforma nunca movimenta dinheiro) ou
    /// confirmar ciência. Cancelar a baixa é estorno:
    /// só AdministradorCliente (D7). Motivo
    /// obrigatório, tudo na trilha; item já resolvido
    /// não resolve de novo. OperadorCliente;
    /// flag desligada ou item de outro vendedor: 404.
    /// </summary>
    [HttpPost("conciliacao/{id:guid}/resolver")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> ResolverConciliacao(
        Guid id,
        [FromBody] ResolverConciliacaoRequest request,
        CancellationToken ct)
    {
        if (request.Acao == AcoesConciliacao.CancelarBaixa
            && User?.IsInRole("AdministradorCliente")
                != true)
            return Forbid();

        var resultado = await _resolverConciliacaoHandler
            .HandleAsync(
                _currentUser.IdCliente, _currentUser.Id,
                id, request.Acao, request.TituloId,
                request.Motivo, ct);
        return resultado switch
        {
            ResolverConciliacaoResult.Sucesso s =>
                Ok(s.Item),
            ResolverConciliacaoResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    private static readonly string[] ErroAmbienteInvalido =
        ["Ambiente inválido: use teste ou producao."];

    private UnprocessableEntityObjectResult AmbienteInvalido() =>
        UnprocessableEntity(new
        {
            Erros = ErroAmbienteInvalido,
        });

    // A URL que o vendedor cadastra no painel do
    // provedor (G3/A4). O endpoint que recebe é a
    // tarefa 4.4; o endereço já nasce estável aqui
    // para ele não precisar recadastrar depois.
    private ProvedorPixResponse RespostaProvedorPix(
        ProvedorPixStatusResult status) =>
        new(
            status.Provedor,
            status.AmbienteAtivo,
            status.Credenciais,
            status.UltimoWebhookEm,
            $"{Request.Scheme}://{Request.Host}" +
            "/financeiro/provedor-pix/webhook/" +
            status.Provedor.Replace('_', '-'));
}

/// <summary>
/// Estado do provedor Pix (tarefa 4.2): sem nenhum
/// valor de credencial; WebhookUrl é o endereço para
/// cadastrar no painel do provedor.
/// </summary>
public sealed record ProvedorPixResponse(
    string Provedor,
    string? AmbienteAtivo,
    IReadOnlyList<CredencialAmbienteResult> Credenciais,
    DateTime? UltimoWebhookEm,
    string WebhookUrl);

/// <summary>
/// Resultado de salvar/testar credencial: estado +
/// resultado do teste de conexão, sem o valor.
/// </summary>
public sealed record CredencialProvedorResponse(
    ProvedorPixResponse Status,
    bool ConexaoTestada,
    string? ErroConexao);

/// <summary>
/// Credencial colada pelo vendedor do painel do
/// provedor (G3). Só entra; nunca é devolvida.
/// </summary>
public sealed record SalvarCredencialProvedorRequest(
    string? AccessToken, string? SegredoWebhook);

/// <summary>Ambiente ativo desejado: teste ou producao (G7).</summary>
public sealed record TrocarAmbienteProvedorRequest(
    string? Ambiente);

/// <summary>
/// Referência fiscal na fatura (tarefa 3.6): tipo +
/// número/chave do documento do vendedor; os dois
/// vazios limpam a referência.
/// </summary>
public sealed record RegistrarReferenciaFiscalRequest(
    string? Tipo, string? Numero);

/// <summary>
/// Cadastro de contrato. As escolhas do vendedor vêm pré-selecionadas
/// com as sugestões aprovadas (0.2-A, 0.3 A2+B1, 0.4 B+D, D2 automático
/// com 7 dias de teste); ele pode mudar qualquer uma antes de salvar.
/// </summary>
public sealed record CriarContratoRequest(
    Guid LicencaId,
    string Tipo,
    string? Periodicidade,
    DateTime DataInicio,
    int DiaVencimento,
    string TipoContagem,
    int QuantidadeContratada,
    long PrecoUnitarioCentavos,
    decimal DescontoPercentual = 0,
    int PeriodoTesteDias = 7,
    int? NumeroParcelas = null,
    string? ReferenciaFiscal = null,
    bool GerarPrimeiroTituloAutomatico = true,
    string PoliticaPosQuitacao = "fim_vigencia_anterior",
    string RegraAmpliacao = "proximo_titulo",
    string RegraTransferencia = "transferencia_gratuita",
    string PoliticaDevolucao = "proporcional",
    ReguaEscolhaRequest? Regua = null,
    // Escolhas da Fase 2 (tarefa 2.6): aplicação dos estágios
    // duros (E2, sugestão manual) e adiamento de fim de semana
    // (E7, sugestão desligada). Nulo = sugestão pré-selecionada.
    string? ModoAplicacaoEstagios = null,
    bool? AdiarEfeitoFimSemana = null,
    // Antecedência da geração automática do próximo título
    // (Fase 3, decisão F2): 10 ou 5 dias; nulo = 10.
    int? AntecedenciaGeracaoDias = null);

public sealed record ReguaEscolhaRequest(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    // Cancelamento (E5, sugestão 90 dias) e encargos (E3,
    // sugestões multa 2% e juros 1% ao mês). Nulo = sugestão
    // semeada; zero desliga o encargo.
    int? DiasAteCancelamento = null,
    decimal? MultaPercentual = null,
    decimal? JurosMensalPercentual = null);

/// <summary>
/// Confirmação de estágio duro (tarefa 2.6): estágio calculado
/// que a tela mostrou e motivo obrigatório para a trilha.
/// </summary>
public sealed record ConfirmarEstagioRequest(
    int Estagio, string Motivo);

/// <summary>Reversão de confirmação (tarefa 2.6): motivo obrigatório.</summary>
public sealed record ReverterConfirmacaoRequest(string Motivo);

/// <summary>
/// Correção do e-mail de cobrança e opt-out do cliente
/// final (tarefa 3.3, decisão F3). E-mail nulo/vazio
/// limpa a correção e volta a valer o cadastrado.
/// </summary>
public sealed record AtualizarAvisosClienteFinalRequest(
    string? EmailCobranca, bool AvisosOptOut);

/// <summary>
/// Geração do próximo título (decisão D3). O vencimento é escolha
/// do vendedor; nulo usa a sugestão (primeiro título na data de
/// início, seguintes no dia de vencimento do contrato).
/// </summary>
public sealed record GerarProximoTituloRequest(DateTime? Vencimento = null);

/// <summary>
/// Baixa manual (decisão D5): valor em centavos, forma da lista
/// fechada (pix_manual, transferencia, boleto, cartao, dinheiro,
/// outro) e data do recebimento — retroativa pode, futura não.
/// </summary>
public sealed record RegistrarBaixaRequest(
    DateTime DataBaixa,
    long ValorCentavos,
    string FormaRecebimento,
    string? Observacao = null);

/// <summary>
/// Renegociação (tarefa 2.7, decisão E4): forma (reagendar,
/// parcelamento, juncao), vencimento escolhido pelo vendedor
/// (na junção, nulo usa a sugestão do período seguinte),
/// parcelas do parcelamento e perdão de encargos com motivo.
/// O valor do acordo é calculado no servidor da composição
/// aberta — nunca vem do corpo.
/// </summary>
public sealed record RenegociarTituloRequest(
    string Forma,
    DateTime? Vencimento = null,
    int? NumeroParcelas = null,
    long ValorPerdoadoCentavos = 0,
    string? MotivoPerdao = null);

/// <summary>
/// Troca de periodicidade (Fase 5, tarefa 5.6, H7):
/// periodicidade destino, novo preço unitário mensal
/// em centavos e desconto percentual que o acompanha,
/// definidos pelo vendedor. Vale só do período
/// seguinte; o valor do período seguinte é calculado
/// no servidor (D4).
/// </summary>
public sealed record AplicarMigracaoPeriodicidadeRequest(
    string? PeriodicidadeDestino,
    long PrecoUnitarioNovoCentavos,
    decimal DescontoNovoPercentual = 0);

/// <summary>Estorno de baixa: motivo obrigatório (decisão D5).</summary>
public sealed record EstornarBaixaRequest(string Motivo);

/// <summary>
/// Ampliação/redução de quantidade (tarefa 1.5): quantidade nova,
/// data da alteração (nula = hoje, futura é rejeitada), motivo
/// para a trilha e vencimento do título de ampliação quando a
/// regra do contrato cobra na hora (nulo = data da alteração).
/// </summary>
public sealed record AlterarQuantidadeRequest(
    int QuantidadeNova,
    DateTime? Data = null,
    string? Motivo = null,
    DateTime? VencimentoTitulo = null);

/// <summary>
/// Resultado do "consultar agora" (tarefa 4.6): estado
/// da cobrança depois da consulta, resultado da
/// conciliação e descrição para a tela — sem
/// credencial nem dado do provedor além disso.
/// </summary>
public sealed record ConsultaPixFaturaResponse(
    string EstadoCobranca,
    string Resultado,
    string Descricao);

/// <summary>
/// Resolução de um item da fila de conciliação
/// (tarefa 4.7): ação da lista fechada
/// (vincular_titulo, baixar_parcial,
/// credito_proximo_titulo, devolver, cancelar_baixa,
/// confirmar), título alvo só no vincular e motivo
/// obrigatório para a trilha. Valor nunca vem do
/// corpo — é o valor pago registrado na fila.
/// </summary>
public sealed record ResolverConciliacaoRequest(
    string? Acao, Guid? TituloId, string? Motivo);
