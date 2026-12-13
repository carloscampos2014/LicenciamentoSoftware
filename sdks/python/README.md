# LicenseManagerSdk — Python

SDK cliente para a API de validação do LicenseManager.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Instalação

```bash
pip install licensemanager-sdk
```

## Uso

```python
from licensemanager_sdk import LicenseManagerClient, LicenseManagerException

client = LicenseManagerClient(
    base_url   = "https://licensemanager-api.enzojb.com.br",
    token      = "seu-token",
    license_id = "guid-da-licenca",
)

try:
    login = client.login("usuario@empresa.com")
    if login.authorized:
        client.heartbeat(login.session_id)
        client.logout(login.session_id)

    inst = client.validate_installation("MACHINE-001")
    if inst.authorized:
        print(f"Instalação: {inst.installation_id}")

except LicenseManagerException as e:
    print(f"Erro {e.status_code}: {e.response_body}")
```

## Requisitos

- Python 3.11+
- requests >= 2.31.0

## Testes

```bash
pip install -r requirements-dev.txt
pytest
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
