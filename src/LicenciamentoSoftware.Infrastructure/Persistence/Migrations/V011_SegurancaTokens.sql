-- Migration V011 — Segurança de tokens (achados 1 e 10 do pentest 2026-12-10)
--
-- Achado 1 (ALTA — refresh token em texto claro): os refresh tokens eram
-- gravados brutos na coluna refresh_token.token_hash, apesar do nome e do
-- comentário em V002 ("armazenados como hash"). A partir desta migration o
-- código grava apenas o SHA-256 (hex minúsculo) do token bruto. Os valores
-- já gravados SÃO o token bruto, então o hash pode ser calculado no banco,
-- preservando todas as sessões ativas (decisão pendente nº 3 do resumo:
-- alternativa seria revogar tudo com UPDATE refresh_token SET revogado = TRUE).
-- encode(sha256(convert_to(...,'UTF8')),'hex') reproduz exatamente
-- SHA256.HashData(UTF8.GetBytes(token)) em hex minúsculo.
-- O filtro só converte valores que ainda não são um hash hex de 64 chars
-- (o token bruto é Base64 de 64 bytes = 88 chars, nunca 64 hex), tornando
-- a migration idempotente.
UPDATE refresh_token
   SET token_hash = encode(sha256(convert_to(token_hash, 'UTF8')), 'hex')
 WHERE token_hash !~ '^[0-9a-f]{64}$';

-- Achado 10 (MÉDIA — TOTP sem proteção contra replay): registro de códigos
-- TOTP já usados, para impedir o reuso do mesmo código dentro da janela de
-- validade (±1 passo de 30 s ⇒ até ~90 s). A chave é (id_usuario, codigo):
-- o mesmo código usado por outro usuário não interfere, e um código diferente
-- do mesmo usuário não é bloqueado. Retenção de 3 minutos (cobre os 90 s de
-- validade + margem); a limpeza é feita a cada registro, sem job externo.
CREATE TABLE IF NOT EXISTS totp_codigo_usado (
    id_usuario UUID        NOT NULL REFERENCES usuario(id),
    codigo     VARCHAR(6)  NOT NULL,
    usado_em   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (id_usuario, codigo)
);

CREATE INDEX IF NOT EXISTS idx_totp_codigo_usado_expiracao
    ON totp_codigo_usado(usado_em);

-- Achado 2 (ALTA — segredo TOTP em texto claro): documenta que as colunas
-- guardam o valor PROTEGIDO com Data Protection, não um hash nem texto claro.
-- O nome das colunas foi mantido por compatibilidade; os valores legados em
-- Base32 continuam válidos e são reescritos cifrados no primeiro uso
-- (upgrade preguiçoso — nenhum usuário perde o 2FA).
COMMENT ON COLUMN usuario.totp_secret_hash IS
    'Segredo TOTP protegido com ASP.NET Core Data Protection (não é hash; nome da coluna mantido por compatibilidade). Valores legados em Base32 são aceitos e atualizados no primeiro uso.';
COMMENT ON COLUMN usuario.totp_secret_pendente IS
    'Segredo TOTP provisório protegido com ASP.NET Core Data Protection. Valores legados em Base32 são aceitos.';
