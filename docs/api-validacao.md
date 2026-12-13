# API de Validação

A API de validação é o ponto de entrada para as aplicações clientes verificarem se uma licença está ativa.

**URL base:** `https://licensemanager-api.enzojb.com.br`

## Autenticação HMAC-SHA256

Toda requisição deve incluir os seguintes headers:

| Header | Descrição |
|---|---|
| `X-Token` | Token da licença (obtido na emissão) |
| `X-Timestamp` | Data/hora UTC no formato ISO-8601 (ex: `2026-08-08T12:00:00Z`) |
| `X-Nonce` | String única por requisição (ex: UUID v4) |
| `X-Signature` | HMAC-SHA256 em hex de `{idLicenca}:{timestamp}:{body}` usando o token como chave |

!!! warning "Janela de tempo"
    O `X-Timestamp` deve estar dentro de **±5 minutos** do horário do servidor.
    Requisições fora dessa janela são rejeitadas como proteção anti-replay.

## Endpoints

### POST /api/validacao/login

Valida o login de um usuário na licença.

**Request:**
```json
{
  "idLicenca": "guid-da-licenca",
  "identificadorUsuario": "usuario@empresa.com"
}
```

**Response 200:**
```json
{
  "autorizado": true,
  "idSessao": "guid-da-sessao"
}
```

---

### POST /api/validacao/heartbeat

Mantém a sessão ativa. Deve ser chamado periodicamente.

**Request:**
```json
{
  "idLicenca": "guid-da-licenca",
  "idSessao": "guid-da-sessao"
}
```

**Response:** `204 No Content`

---

### POST /api/validacao/logout

Encerra a sessão (idempotente).

**Request:**
```json
{
  "idLicenca": "guid-da-licenca",
  "idSessao": "guid-da-sessao"
}
```

**Response:** `204 No Content`

---

### POST /api/validacao/instalacao

Valida ou registra uma instalação na máquina.

**Request:**
```json
{
  "idLicenca": "guid-da-licenca",
  "identificadorMaquina": "NOME-DA-MAQUINA"
}
```

**Response 200:**
```json
{
  "autorizado": true,
  "idInstalacao": "guid-da-instalacao",
  "jaRegistrada": false
}
```

## Códigos de erro

| Código | Significado |
|---|---|
| `401` | Token inválido ou expirado |
| `404` | Licença não encontrada |
| `422` | Dados inválidos, licença inativa/expirada ou suspensa/cancelada pela régua financeira (estágios 4 e 5) |
| `429` | Rate limit excedido |

## Status financeiro na validação (módulo financeiro)

Quando a licença tem contrato financeiro e o módulo está ativo para o
vendedor, as respostas de `POST /api/validacao/login` e
`POST /api/validacao/instalacao` ganham campos aditivos com o estágio
da régua de inadimplência. Sem contrato financeiro, a resposta é
exatamente a de sempre — os campos nem aparecem, e integrações
antigas não quebram.

| Campo | Significado |
|---|---|
| `estagio` | 0 a vencer, 1 vencido, 2 tolerância, 3 restrito, 4 suspenso, 5 cancelado |
| `statusFinanceiro` | `a_vencer`, `vencida`, `tolerancia`, `restrita`, `suspensa` ou `cancelada` |
| `vencimento` | Vencimento do título que manda na régua (`AAAA-MM-DD`); ausente sem título aberto |
| `quantidadeContratada` | Quantidade contratada (usuários ou instalações, conforme o contrato) |
| `prazoXDias` | Prazo X por usuário: dias de atraso até o bloqueio |
| `diasAtraso` | Dias de atraso do título que manda (data de America/Sao_Paulo) |
| `proximoMarcoEm` | Data em que o estágio sobe se nada for pago (`AAAA-MM-DD`); ausente no estágio final |
| `mensagem` | Mensagem-padrão nos estágios 4 e 5 (`Licença suspensa.` / `Licença cancelada.`) |

Comportamento por estágio:

- **Estágios 0 a 3 — HTTP 200 com aviso.** A licença valida; os campos
  dizem a pendência e quando ela vira suspensão (`proximoMarcoEm`),
  para o software avisar o usuário antes do corte.
- **Estágios 4 e 5 — HTTP 422.** O corpo traz `erro` e `mensagem` com
  a mensagem-padrão, mais os campos acima.

Exemplo — mensal por usuário, título vencido em 10/12/2026, X = 15
dias. Em 20/12 (10 dias de atraso, restrito), o login responde 200:

```json
{
  "autorizado": true,
  "idSessao": "guid-da-sessao",
  "estagio": 3,
  "statusFinanceiro": "restrita",
  "vencimento": "2026-12-10",
  "quantidadeContratada": 3,
  "prazoXDias": 15,
  "diasAtraso": 10,
  "proximoMarcoEm": "2026-12-25"
}
```

Em 25/12, a mesma chamada responde 422:

```json
{
  "erro": "Licença suspensa.",
  "estagio": 4,
  "statusFinanceiro": "suspensa",
  "vencimento": "2026-12-10",
  "quantidadeContratada": 3,
  "prazoXDias": 15,
  "diasAtraso": 15,
  "proximoMarcoEm": "2027-03-10",
  "mensagem": "Licença suspensa."
}
```

!!! warning "Quem bloqueia é o software do vendedor"
    A plataforma devolve o status; ela não cadastra usuários nem
    bloqueia login por conta própria. No contrato por usuário, o
    bloqueio após X dias — mostrar `mensagem` e impedir o acesso —
    acontece no software do vendedor ao ler `suspensa`/`cancelada`
    (ou o 422). Sem essa leitura na integração, o bloqueio por
    usuário não acontece. Baixado o título, a validação seguinte já
    volta a autorizar.
