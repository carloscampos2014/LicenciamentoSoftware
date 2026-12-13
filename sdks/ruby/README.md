# licensemanager-sdk — Ruby

SDK cliente para a API de validação do LicenseManager. Compatível com Ruby 3.0+ e Ruby on Rails.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Instalação

```ruby
# Gemfile
gem "licensemanager-sdk"
```

```bash
bundle install
```

Ou diretamente:

```bash
gem install licensemanager-sdk
```

## Uso (Ruby puro)

```ruby
require "licensemanager_sdk"

client = LicenseManagerSdk::Client.new(
  base_url:   "https://licensemanager-api.enzojb.com.br",
  token:      "seu-token",
  license_id: "guid-da-licenca"
)

login = client.login("usuario@empresa.com")
if login.authorized
  client.heartbeat(login.session_id)
  client.logout(login.session_id)
end

inst = client.validate_installation("MACHINE-001")
puts "Instalação: #{inst.installation_id}" if inst.authorized
```

## Uso (Rails — initializer)

```ruby
# config/initializers/licensemanager.rb
require "licensemanager_sdk"

LICENSE_CLIENT = LicenseManagerSdk::Client.new(
  base_url:   ENV.fetch("LICENSE_API_URL"),
  token:      ENV.fetch("LICENSE_TOKEN"),
  license_id: ENV.fetch("LICENSE_ID")
)
```

## Testes

```bash
bundle exec rspec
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
