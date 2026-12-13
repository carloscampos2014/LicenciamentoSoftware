# licensemanager-sdk — Rust

SDK cliente para a API de validação do LicenseManager.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Cargo.toml

```toml
[dependencies]
licensemanager-sdk = "1.0"
tokio = { version = "1", features = ["full"] }
```

## Uso

```rust
use licensemanager_sdk::{LicenseManagerClient, LicenseManagerConfig};

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let client = LicenseManagerClient::new(LicenseManagerConfig {
        base_url:   "https://licensemanager-api.enzojb.com.br".into(),
        token:      "seu-token".into(),
        license_id: "guid-da-licenca".into(),
        timeout_secs: None,
    })?;

    let login = client.login("usuario@empresa.com").await?;
    if login.authorized {
        if let Some(session_id) = &login.session_id {
            client.heartbeat(session_id).await?;
            client.logout(session_id).await?;
        }
    }

    let inst = client.validate_installation("MACHINE-001").await?;
    if inst.authorized {
        println!("Instalação: {:?}", inst.installation_id);
    }

    Ok(())
}
```

## Testes

```bash
cargo test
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
