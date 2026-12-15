using System.Security.Cryptography;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Estado do provedor Pix do vendedor para a tela
/// (Fase 4, tarefa 4.2): ambiente ativo e o que está
/// configurado em cada ambiente, sem nenhum valor de
/// credencial. Flag desligada responde módulo
/// inativo, sem vazar dado (D7). A tela e os
/// endpoints são só do AdministradorCliente (G3) —
/// a trava de papel é do controller.
/// </summary>
public sealed class ObterProvedorPixHandler
{
    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;

    public ObterProvedorPixHandler(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais)
    {
        _contratos = contratos;
        _credenciais = credenciais;
    }

    public async Task<ObterProvedorPixResult> HandleAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new ObterProvedorPixResult.ModuloInativo();

        var status = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        return new ObterProvedorPixResult.Sucesso(status);
    }
}

public abstract record ObterProvedorPixResult
{
    private ObterProvedorPixResult() { }
    public sealed record Sucesso(ProvedorPixStatusResult Status)
        : ObterProvedorPixResult;
    public sealed record ModuloInativo : ObterProvedorPixResult;
}

/// <summary>
/// Salva a credencial que o vendedor colou do painel
/// do provedor (decisão G3): testa a conexão na hora,
/// guarda token e segredo criptografados e nunca
/// devolve o valor — a resposta é só o estado.
/// Colar outra por cima substitui; a antiga deixa de
/// valer e o teste anterior zera até o novo passar,
/// porque produção só ativa testada (G7). Teste que
/// falha não impede salvar (o vendedor corrige
/// colando de novo), mas fica registrado na trilha e
/// na resposta — credencial errada não finge ativa.
/// </summary>
public sealed class SalvarCredencialProvedorHandler
{
    public const int ValorTamanhoMaximo = 512;

    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IProtetorCredencialProvedor _protetor;
    private readonly IProvedorPix _provedor;
    private readonly IUnitOfWork _uow;

    public SalvarCredencialProvedorHandler(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        IProtetorCredencialProvedor protetor,
        IProvedorPix provedor,
        IUnitOfWork uow)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _protetor = protetor;
        _provedor = provedor;
        _uow = uow;
    }

    public async Task<SalvarCredencialProvedorResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario,
            AmbienteProvedor ambiente,
            string? accessToken, string? segredoWebhook,
            CancellationToken ct = default)
    {
        var token = Limpar(accessToken);
        var segredo = Limpar(segredoWebhook);
        var erros = Validar(token, segredo);
        if (erros.Count > 0)
            return new SalvarCredencialProvedorResult
                .Invalido(erros);

        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new SalvarCredencialProvedorResult
                .ModuloInativo();

        // Teste de conexão ao salvar (G3), com o valor
        // em claro só em memória, antes de gravar.
        var teste = await _provedor.TestarConexaoAsync(
            new CredencialProvedor(ambiente, token!, segredo),
            ct);

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var substituiu = await _credenciais.SalvarAsync(
                _uow.Connection, _uow.Transaction,
                idCliente, ambiente,
                _protetor.Proteger(token!),
                _protetor.Proteger(segredo!),
                teste.Sucesso, idUsuario, ct);
            var textoAmbiente =
                AmbienteProvedorTexto.ParaTexto(ambiente);
            await _credenciais.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, idCliente,
                substituiu
                    ? "credencial_provedor_substituida"
                    : "credencial_provedor_cadastrada",
                $"Credencial do provedor Pix " +
                $"{(substituiu ? "substituída" : "cadastrada")} " +
                $"no ambiente {textoAmbiente}; teste de " +
                $"conexão {(teste.Sucesso ? "com sucesso" : "falhou")}. " +
                "O valor nunca é exibido.",
                idUsuario,
                JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    Provedor = _credenciais.Provedor,
                    Ambiente = textoAmbiente,
                    TesteConexao = teste.Sucesso
                        ? "sucesso"
                        : "falha",
                    ErroTeste = teste.Erro?.Tipo.ToString(),
                }),
                ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var status = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        return new SalvarCredencialProvedorResult.Sucesso(
            status, teste.Sucesso, teste.Erro?.Mensagem);
    }

    private static List<string> Validar(
        string? token, string? segredo)
    {
        var erros = new List<string>();
        if (token is null)
            erros.Add(
                "Cole o Access Token da aplicação no " +
                "painel do provedor.");
        if (segredo is null)
            erros.Add(
                "Cole o segredo do webhook da aplicação " +
                "no painel do provedor.");
        if ((token is not null
                && token.Length > ValorTamanhoMaximo)
            || (segredo is not null
                && segredo.Length > ValorTamanhoMaximo))
        {
            erros.Add(
                $"Credencial com no máximo " +
                $"{ValorTamanhoMaximo} caracteres.");
        }
        if ((token is not null && token.Any(char.IsControl))
            || (segredo is not null
                && segredo.Any(char.IsControl)))
        {
            erros.Add(
                "Credencial sem quebras de linha nem " +
                "caracteres de controle — cole só o valor.");
        }
        return erros;
    }

    private static string? Limpar(string? valor) =>
        string.IsNullOrWhiteSpace(valor)
            ? null
            : valor.Trim();
}

public abstract record SalvarCredencialProvedorResult
{
    private SalvarCredencialProvedorResult() { }
    public sealed record Sucesso(
        ProvedorPixStatusResult Status,
        bool ConexaoTestada,
        string? ErroConexao)
        : SalvarCredencialProvedorResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : SalvarCredencialProvedorResult;
    public sealed record ModuloInativo
        : SalvarCredencialProvedorResult;
}

/// <summary>
/// Remove a credencial de um ambiente. Sem credencial
/// no ambiente ativo, a fatura sai sem Pix e a baixa
/// volta a ser manual (critério da issue #297) —
/// nada quebra. Remover o que não existe responde
/// não encontrada, sem vazar dado.
/// </summary>
public sealed class RemoverCredencialProvedorHandler
{
    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IUnitOfWork _uow;

    public RemoverCredencialProvedorHandler(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        IUnitOfWork uow)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _uow = uow;
    }

    public async Task<RemoverCredencialProvedorResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario,
            AmbienteProvedor ambiente,
            CancellationToken ct = default)
    {
        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new RemoverCredencialProvedorResult
                .NaoEncontrada();

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var removeu = await _credenciais.RemoverAsync(
                _uow.Connection, _uow.Transaction,
                idCliente, ambiente, ct);
            if (!removeu)
            {
                await _uow.RollbackAsync(ct);
                return new RemoverCredencialProvedorResult
                    .NaoEncontrada();
            }

            var textoAmbiente =
                AmbienteProvedorTexto.ParaTexto(ambiente);
            await _credenciais.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, idCliente,
                "credencial_provedor_removida",
                $"Credencial do provedor Pix removida do " +
                $"ambiente {textoAmbiente}; sem credencial " +
                "ativa, a fatura sai sem Pix e a baixa é " +
                "manual.",
                idUsuario,
                JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    Provedor = _credenciais.Provedor,
                    Ambiente = textoAmbiente,
                }),
                ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var status = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        return new RemoverCredencialProvedorResult
            .Sucesso(status);
    }
}

public abstract record RemoverCredencialProvedorResult
{
    private RemoverCredencialProvedorResult() { }
    public sealed record Sucesso(ProvedorPixStatusResult Status)
        : RemoverCredencialProvedorResult;
    public sealed record NaoEncontrada
        : RemoverCredencialProvedorResult;
}

/// <summary>
/// Testa de novo a credencial já cadastrada, sem o
/// vendedor colar o valor outra vez: descriptografa
/// em memória, consulta o provedor e, com sucesso,
/// marca a conexão testada — é o que libera ativar
/// produção (G7). Falha fica na trilha e na resposta;
/// o último sucesso anterior não é apagado.
/// </summary>
public sealed class TestarCredencialProvedorHandler
{
    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IProtetorCredencialProvedor _protetor;
    private readonly IProvedorPix _provedor;
    private readonly IUnitOfWork _uow;

    public TestarCredencialProvedorHandler(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        IProtetorCredencialProvedor protetor,
        IProvedorPix provedor,
        IUnitOfWork uow)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _protetor = protetor;
        _provedor = provedor;
        _uow = uow;
    }

    public async Task<TestarCredencialProvedorResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario,
            AmbienteProvedor ambiente,
            CancellationToken ct = default)
    {
        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new TestarCredencialProvedorResult
                .NaoEncontrada();

        var linha = await _credenciais.BuscarAsync(
            idCliente, ambiente, ct);
        if (linha is null)
            return new TestarCredencialProvedorResult
                .NaoEncontrada();

        CredencialProvedor credencial;
        try
        {
            credencial = new CredencialProvedor(
                ambiente,
                _protetor.Desproteger(
                    linha.AccessTokenProtegido),
                _protetor.Desproteger(
                    linha.SegredoWebhookProtegido));
        }
        catch (CryptographicException)
        {
            return new TestarCredencialProvedorResult
                .Invalido(
                [
                    "A credencial guardada não pôde ser " +
                    "lida (chave de proteção). Cole a " +
                    "credencial de novo para recadastrar.",
                ]);
        }

        var teste = await _provedor.TestarConexaoAsync(
            credencial, ct);
        var textoAmbiente =
            AmbienteProvedorTexto.ParaTexto(ambiente);

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            if (teste.Sucesso)
            {
                await _credenciais.MarcarConexaoTestadaAsync(
                    _uow.Connection, _uow.Transaction,
                    idCliente, ambiente, ct);
            }
            await _credenciais.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, idCliente,
                "credencial_provedor_testada",
                $"Teste de conexão da credencial do " +
                $"ambiente {textoAmbiente} " +
                $"{(teste.Sucesso ? "com sucesso" : "falhou")}.",
                idUsuario,
                JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    Provedor = _credenciais.Provedor,
                    Ambiente = textoAmbiente,
                    TesteConexao = teste.Sucesso
                        ? "sucesso"
                        : "falha",
                    ErroTeste = teste.Erro?.Tipo.ToString(),
                }),
                ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var status = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        return new TestarCredencialProvedorResult.Sucesso(
            status, teste.Sucesso, teste.Erro?.Mensagem);
    }
}

public abstract record TestarCredencialProvedorResult
{
    private TestarCredencialProvedorResult() { }
    public sealed record Sucesso(
        ProvedorPixStatusResult Status,
        bool ConexaoTestada,
        string? ErroConexao)
        : TestarCredencialProvedorResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : TestarCredencialProvedorResult;
    public sealed record NaoEncontrada
        : TestarCredencialProvedorResult;
}

/// <summary>
/// Troca o ambiente ativo do vendedor — um só, teste
/// ou produção (decisão G7). Só ativa ambiente com
/// credencial cadastrada, e produção só com token e
/// segredo de produção testados com sucesso: cobrança
/// de teste nunca nasce em fatura de produção nem o
/// contrário, porque a cobrança usa a credencial do
/// ambiente ativo (tarefa 4.3).
/// </summary>
public sealed class TrocarAmbienteProvedorHandler
{
    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IUnitOfWork _uow;

    public TrocarAmbienteProvedorHandler(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        IUnitOfWork uow)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _uow = uow;
    }

    public async Task<TrocarAmbienteProvedorResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario,
            AmbienteProvedor ambiente,
            CancellationToken ct = default)
    {
        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new TrocarAmbienteProvedorResult
                .ModuloInativo();

        var status = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        var textoAmbiente =
            AmbienteProvedorTexto.ParaTexto(ambiente);
        var credencial = status.Credenciais.First(c =>
            string.Equals(
                c.Ambiente, textoAmbiente,
                StringComparison.Ordinal));
        if (!credencial.Configurada)
        {
            return new TrocarAmbienteProvedorResult.Invalido(
            [
                $"Cadastre a credencial do ambiente " +
                $"{textoAmbiente} antes de ativá-lo.",
            ]);
        }
        if (ambiente == AmbienteProvedor.Producao
            && credencial.ConexaoTestadaEm is null)
        {
            return new TrocarAmbienteProvedorResult.Invalido(
            [
                "Produção só ativa com a credencial de " +
                "produção testada com sucesso — use " +
                "\"Testar conexão\" antes de virar a chave.",
            ]);
        }

        // Já é o ambiente ativo: no-op, sem trilha nova
        // fingindo uma troca.
        if (string.Equals(
                status.AmbienteAtivo, textoAmbiente,
                StringComparison.Ordinal))
        {
            return new TrocarAmbienteProvedorResult
                .Sucesso(status);
        }

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _credenciais.TrocarAmbienteAtivoAsync(
                _uow.Connection, _uow.Transaction,
                idCliente, ambiente, ct);
            await _credenciais.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, idCliente,
                "ambiente_provedor_alterado",
                $"Ambiente ativo do provedor Pix trocado " +
                $"de {status.AmbienteAtivo ?? "nenhum"} " +
                $"para {textoAmbiente}.",
                idUsuario,
                JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    Provedor = _credenciais.Provedor,
                    AmbienteAnterior = status.AmbienteAtivo,
                    Ambiente = textoAmbiente,
                }),
                ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var atualizado = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        return new TrocarAmbienteProvedorResult
            .Sucesso(atualizado);
    }
}

public abstract record TrocarAmbienteProvedorResult
{
    private TrocarAmbienteProvedorResult() { }
    public sealed record Sucesso(ProvedorPixStatusResult Status)
        : TrocarAmbienteProvedorResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : TrocarAmbienteProvedorResult;
    public sealed record ModuloInativo
        : TrocarAmbienteProvedorResult;
}
