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
| `422` | Dados inválidos, licença inativa/expirada, suspensa/cancelada pela régua financeira (estágios 4 e 5) ou instalação nova recusada por pendência financeira (estágio 2 em diante) |
| `429` | Limite de instalações atingido ou rate limit excedido |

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
| `estagioCalculado` | Estágio calculado pela régua na leitura, antes da aplicação automática do job (tarefas 2.6/5.4) |
| `aguardandoConfirmacao` | `true` só quando o cancelamento (5) calculado espera o clique do vendedor (H5) |
| `efeitoAdiadoEm` | Data em que o efeito adiado por fim de semana/feriado passa a valer (`AAAA-MM-DD`), quando o vendedor ligou o adiamento |

Desde a tarefa 2.6, `estagio`/`statusFinanceiro` são o estágio
**aplicado** — o efeito que já vale. Desde a tarefa 5.4 (decisão
H2), restrito (3) e suspenso (4) são automáticos para todos, sem
flag nem confirmação do vendedor: quem aplica é o job diário das
00:55 (America/Sao_Paulo), depois da conferência no provedor e
nunca antes do aviso de tolerância tentado. Antes da aplicação
gravada, a resposta traz o teto aplicado (tolerância ou o último
estágio gravado) com `estagioCalculado` dizendo o que a régua já
calculou. O cancelamento (5) sempre pede confirmação: sem ela,
devolve `suspensa` com `aguardandoConfirmacao: true`, e só vira
`cancelada` depois do clique do administrador do vendedor.

Comportamento por estágio aplicado:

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

## Efeito por usuário (módulo financeiro)

No contrato por usuário, a fronteira é o status devolvido — a
plataforma não cadastra usuários do software do vendedor, não tem
papel para eles e não bloqueia login por conta própria:

- **Estágios 1 a 3 — login permitido.** A validação responde `200`
  com a pendência (`vencida`, `tolerancia`, `restrita`), os dias de
  atraso e o prazo X (`prazoXDias`): o software avisa o usuário e
  deixa entrar.
- **A partir de X dias — suspensa.** No estágio 4 a resposta é `422`
  com `statusFinanceiro: "suspensa"` e a mensagem-padrão em
  `mensagem` (`Licença suspensa.`), para o software do vendedor
  bloquear o login mostrando essa mensagem. No estágio 5, o mesmo
  com `cancelada`.
- **Baixou, volta a permitir.** Quitado o título vencido mais
  antigo, a validação seguinte já autoriza de novo, sem ninguém
  mexer na licença nem no usuário.

Exemplo — mensal por usuário, X = 15 dias, título vencido em
10/12/2026: em 24/12 (14 dias de atraso) o login ainda responde
`200` com `restrita`; em 25/12 responde `422` com `suspensa` e a
mensagem-padrão. Se o título for baixado em 25/12, o login seguinte
já volta a responder `200`.

Sem contrato financeiro, ou com o módulo desligado para o vendedor,
nada disso se aplica: o login valida como sempre validou.

## Efeito por instalação (módulo financeiro)

No contrato por instalação, a régua também fecha a porta de
crescimento enquanto houver título vencido:

- **Estágio 2 (tolerância) em diante — instalação nova recusada.**
  Registrar uma máquina adicional responde `422` com motivo
  financeiro explícito no campo `erro`, mais os campos do status
  financeiro (`estagio`, `statusFinanceiro`, `vencimento`,
  `diasAtraso`, `proximoMarcoEm`). É um erro distinto do limite de
  instalações atingido (`429`): aqui há vaga contratada livre, o
  que falta é regularizar o título vencido.
- **Quem já está registrado não é cortado.** Máquinas registradas
  seguem validando normalmente nos estágios 2 e 3, com o aviso de
  pendência; só recebem `422` de licença suspensa no estágio 4 (e
  cancelada no 5), como no comportamento por estágio acima.
- **Troca de máquina continua permitida.** Liberar a instalação
  antiga e registrar a nova é o mesmo posto em outra máquina, não
  uma instalação adicional: a troca é aceita mesmo com a pendência,
  sem passar da quantidade contratada, e cada liberação vale para
  uma substituição.
- **Ampliação de quantidade também é recusada** a partir do estágio
  2: não dá para contratar mais instalações (ou usuários) devendo.
  Redução continua permitida.
- **Pagou, destrava na hora.** Quitado o título vencido mais antigo,
  o estágio é recalculado na consulta seguinte e a instalação nova
  volta a ser aceita, sem ninguém mexer na licença.

Exemplo — mensal por instalação, título vencido em 10/12/2026. Em
12/12 (2 dias de atraso, tolerância), instalar numa máquina nova
responde `422`:

```json
{
  "erro": "Nova instalação recusada: licença com pendência financeira (estágio 2 — tolerancia). Regularize o título vencido para instalar em uma máquina nova; máquinas já registradas seguem validando e a troca de máquina continua permitida.",
  "estagio": 2,
  "statusFinanceiro": "tolerancia",
  "vencimento": "2026-12-10",
  "quantidadeContratada": 3,
  "prazoXDias": 15,
  "diasAtraso": 2,
  "proximoMarcoEm": "2026-12-16"
}
```

Sem contrato financeiro, ou com o módulo desligado para o vendedor,
nada disso se aplica: a instalação registra como sempre registrou.
