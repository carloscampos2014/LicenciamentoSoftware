# LicenseManagerSdk — C#/.NET

SDK cliente para a API de validação do LicenseManager.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Instalação

```bash
dotnet add package LicenseManagerSdk
```

## Uso

```csharp
using LicenseManagerSdk;

var client = new LicenseManagerClient(
    baseUrl:   "https://licensemanager-api.enzojb.com.br",
    token:     "seu-token-de-licenca",
    licenseId: "guid-da-licenca"
);

// Validar login de usuário
var login = await client.LoginAsync("usuario@empresa.com");
if (login.Authorized)
{
    var sessionId = login.SessionId!;

    // Heartbeat periódico (a cada N minutos, conforme TempoLimiteSessaoHoras da licença)
    await client.HeartbeatAsync(sessionId);

    // Logout ao fechar o app
    await client.LogoutAsync(sessionId);
}

// Validar instalação na máquina
var installation = await client.ValidateInstallationAsync(
    machineId: Environment.MachineName
);
if (installation.Authorized)
{
    Console.WriteLine($"Instalação registrada: {installation.InstallationId}");
}
```

## Targets suportados

- .NET 6.0
- .NET 8.0
- .NET 10.0

## Testes

```bash
dotnet test sdks/csharp/LicenseManagerSdk.Tests
```

## Inadimplência e bloqueio por usuário (módulo financeiro)

Quando a licença tem contrato financeiro e o módulo está ativo para
o vendedor, a resposta de validação traz campos aditivos de estágio
da régua de inadimplência (`estagio`, `statusFinanceiro`,
`vencimento`, `quantidadeContratada`, `prazoXDias`, `diasAtraso`,
`proximoMarcoEm`, `mensagem`). Nos estágios 1 a 3 a resposta é
`200` com a pendência — login permitido, aviso é com a sua
aplicação. A partir do prazo X (estágio 4), a resposta é `422` com
`statusFinanceiro: "suspensa"` e a mensagem-padrão em `mensagem`.

A plataforma devolve o status; ela não cadastra usuários nem
bloqueia login por conta própria. **Bloquear o login após X dias,
mostrando `mensagem`, é comportamento da sua integração** ao ler
`suspensa`/`cancelada` (ou o `422`) — sem essa leitura, o bloqueio
por usuário não acontece. Baixado o título vencido, a validação
seguinte já volta a autorizar. Detalhes e exemplos na documentação
da API de validação (`docs/api-validacao.md` no repositório).
