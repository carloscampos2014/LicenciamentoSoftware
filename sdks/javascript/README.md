# licensemanager-sdk — JavaScript / TypeScript

SDK cliente para a API de validação do LicenseManager. Funciona em Node.js e browser.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Instalação

```bash
npm install licensemanager-sdk
```

## Uso (TypeScript)

```typescript
import { LicenseManagerClient } from 'licensemanager-sdk';

const client = new LicenseManagerClient({
  baseUrl:   'https://licensemanager-api.enzojb.com.br',
  token:     'seu-token',
  licenseId: 'guid-da-licenca',
});

const login = await client.login('usuario@empresa.com');
if (login.authorized) {
  await client.heartbeat(login.sessionId!);
  await client.logout(login.sessionId!);
}

const inst = await client.validateInstallation('MACHINE-001');
if (inst.authorized) {
  console.log('Instalação:', inst.installationId);
}
```

## Uso (JavaScript ESM)

```js
import { LicenseManagerClient } from 'licensemanager-sdk';
```

## Uso (CommonJS)

```js
const { LicenseManagerClient } = require('licensemanager-sdk');
```

## Testes

```bash
npm test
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
