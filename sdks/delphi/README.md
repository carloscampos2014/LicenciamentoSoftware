# LicenseManagerSdk — Delphi

SDK cliente para a API de validação do LicenseManager.
Compatível com **Delphi 10.4 Sydney** e superior.
Sem dependências externas — usa apenas a RTL padrão.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Instalação

Copie o arquivo `LicenseManagerSdk.pas` para o diretório do seu projeto
e adicione ao `uses` da sua unit.

## Uso

```pascal
uses
  LicenseManagerSdk;

procedure TForm1.BtnValidarClick(Sender: TObject);
var
  Client: TLicenseManagerClient;
  Login: TLoginResult;
  Inst: TInstallationResult;
begin
  Client := TLicenseManagerClient.Create(
    'https://licensemanager-api.enzojb.com.br',
    'seu-token-de-licenca',
    'guid-da-licenca'
  );
  try
    // Validar login
    Login := Client.Login('usuario@empresa.com');
    if Login.Authorized then
    begin
      ShowMessage('Login autorizado! Sessão: ' + Login.SessionId);

      // Heartbeat periódico (chamar a cada N minutos)
      Client.Heartbeat(Login.SessionId);

      // Logout ao fechar o app
      Client.Logout(Login.SessionId);
    end
    else
      ShowMessage('Login não autorizado.');

    // Validar instalação
    Inst := Client.ValidateInstallation(GetEnvironmentVariable('COMPUTERNAME'));
    if Inst.Authorized then
      ShowMessage('Instalação autorizada: ' + Inst.InstallationId);

  except
    on E: ELicenseManagerException do
      ShowMessage(Format('Erro %d: %s', [E.StatusCode, E.ResponseBody]));
  end;
  Client.Free;
end;
```

## Uso em serviço Windows (sem VCL)

```pascal
uses
  LicenseManagerSdk, System.SysUtils;

var
  Client: TLicenseManagerClient;
  Login: TLoginResult;
begin
  Client := TLicenseManagerClient.Create(
    'https://licensemanager-api.enzojb.com.br',
    GetEnvironmentVariable('LICENSE_TOKEN'),
    GetEnvironmentVariable('LICENSE_ID')
  );
  try
    Login := Client.Login('service-account');
    if Login.Authorized then
      Writeln('Sessão: ' + Login.SessionId);
  finally
    Client.Free;
  end;
end.
```

## Requisitos

- Delphi 10.4 Sydney ou superior
- Windows (usa `System.Net.HttpClient` que é multiplataforma, mas o SDK foi validado no Windows)
- Sem dependências NuGet/GetIt

## Distribuição

O SDK é uma única unit Pascal (`LicenseManagerSdk.pas`).
Baixe diretamente de:
https://github.com/carloscampos2014/LicenciamentoSoftware/releases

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
