# LicenseManagerSdk — PHP

SDK cliente para a API de validação do LicenseManager. Compatível com PHP 7.4+.

> **Para usar:** crie sua conta grátis em https://licensemanager.enzojb.com.br, crie uma aplicação e uma licença, e use o token e o ID da licença nos exemplos abaixo.

## Instalação

```bash
composer require carloscampos2014/licensemanager-sdk
```

## Uso

```php
<?php
require 'vendor/autoload.php';

use LicenseManager\Sdk\LicenseManagerClient;
use LicenseManager\Sdk\LicenseManagerException;

$client = new LicenseManagerClient(
    baseUrl:   'https://licensemanager-api.enzojb.com.br',
    token:     'seu-token-de-licenca',
    licenseId: 'guid-da-licenca'
);

try {
    // Validar login
    $login = $client->login('usuario@empresa.com');
    if ($login->authorized) {
        echo "Sessão: {$login->sessionId}\n";

        // Heartbeat periódico
        $client->heartbeat($login->sessionId);

        // Logout
        $client->logout($login->sessionId);
    }

    // Validar instalação
    $inst = $client->validateInstallation(gethostname());
    if ($inst->authorized) {
        echo "Instalação: {$inst->installationId}\n";
    }

} catch (LicenseManagerException $e) {
    echo "Erro {$e->getStatusCode()}: {$e->getResponseBody()}\n";
}
```

## Uso com Laravel

```php
// config/services.php
'licensemanager' => [
    'url'        => env('LICENSE_MANAGER_URL'),
    'token'      => env('LICENSE_MANAGER_TOKEN'),
    'license_id' => env('LICENSE_MANAGER_LICENSE_ID'),
],

// AppServiceProvider.php
$this->app->singleton(LicenseManagerClient::class, fn() =>
    new LicenseManagerClient(
        config('services.licensemanager.url'),
        config('services.licensemanager.token'),
        config('services.licensemanager.license_id'),
    )
);
```

## Requisitos

- PHP 7.4+
- Extensões: `ext-curl`, `ext-json`

## Testes

```bash
composer install
composer test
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
