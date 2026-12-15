# Spec da Fase 4 — Pix e Conciliação

A fatura em PDF passa a trazer o QR Code e o copia-e-cola do Pix da conta do próprio vendedor. O cliente final paga, o provedor avisa, a plataforma baixa o título, estende a vigência e reverte o estágio — sem ninguém digitar nada. O que não casa além da tolerância de R$ 1,00 (G5) vai para uma fila de conciliação manual, nunca para uma baixa inventada.

- **Base:** Specs das Fases 0–3 (PRs #309, #311, #319, #332; Fases 0–3 concluídas, Fase 3 fechada em 15/12/2026)
- **Cronograma:** Fase 4, tarefas 4.1 a 4.7 — issues #296 a #302
- **Status:** FINAL — 7 de 7 decisões fechadas em 15/12/2026

## 1. Contexto e objetivo

As Fases 0 a 3 estão em produção: contrato sobre licença existente, título com valor fotografado, baixa manual e estorno com vigência derivada, régua de inadimplência calculada na leitura com confirmação do vendedor nos estágios duros, renegociação, título e fatura gerados por jobs da plataforma, avisos nos marcos com a fatura em PDF anexada e referência fiscal registrada. O PDF já tem o espaço do Pix reservado desde a 3.5. O que ainda é manual: **receber o pagamento** — o cliente final paga fora da plataforma e o vendedor dá a baixa à mão.

**Objetivo da Fase 4:** pagar uma fatura Pix de teste ponta a ponta — QR, pagamento, webhook, baixa, licença estendida — e forçar uma duplicidade e uma divergência de valor para ver a repetição sem duplicar e a fila manual funcionando (marco de saída do cronograma). O dinheiro cai **direto na conta do vendedor no provedor**; a plataforma nunca guarda dinheiro nem dado de cartão.

**Provedor primeiro: Mercado Pago** (decisão 0.5 da Fase 0 — Carlos tem conta pessoal e não tem empresa; a aplicação sandbox “LicenseManager”, API de Orders, já existe desde 11/12/2026, com credenciais de teste e contas de teste vendedor/comprador). A camada de integração nasce atrás de uma interface de provedor, para um segundo provedor (ex.: Asaas) entrar depois sem redesenhar cobrança, webhook ou conciliação.

### O que já existe e a Fase 4 reaproveita

- **Fatura e PDF:** fotografia imutável, numeração mês/ano/documento/sequência, substituta ligada, PDF sob demanda (PDFsharp 6.2.4 MIT fixado) com espaço do Pix reservado e a regra de multa/juros declarada (F4).
- **Baixa com decomposição:** a baixa já sabe abater juros → multa → principal (E3), estender a vigência só na quitação e reverter o estágio na leitura (E1). A baixa automática reusa esse caminho de produção — não cria um segundo.
- **Idempotência no banco:** já existe índice único parcial (título, id da transação do provedor) desde a V012, esperando exatamente esta fase.
- **Criptografia:** o padrão Data Protection já protege o segredo TOTP; credencial de provedor segue o mesmo padrão, com finalidade própria.
- **Jobs:** Hangfire + `IScheduledJob` na VM de 951 MB — conferência periódica entra como job em lotes, sem varredura pesada.
- **API de Orders do Mercado Pago** (documentação oficial consultada em 15/12/2026): cobrança Pix via `POST /v1/orders` com `external_reference` obrigatório (até 64 caracteres) e `expiration_time`; a resposta traz a string EMV do QR/copia-e-cola e, após o pagamento, o `e2e_id`. Webhook do tópico `orders` com assinatura secreta por aplicação/ambiente no cabeçalho `x-signature` (HMAC-SHA256); a notificação traz só o id do recurso — o detalhe é consultado na API. Em teste, order com valores predefinidos aprova sozinha, o que permite o marco de saída sem pagamento real.

### Fora de escopo desta fase

- **Cartão, boleto e outros meios:** só Pix. A interface de provedor não impede, mas nenhuma tela, teste ou promessa cobre outro meio.
- **Devolução de dinheiro pela plataforma:** quem devolve Pix é o vendedor, na conta dele. A plataforma nunca movimenta dinheiro — mas, sabendo do estorno confirmado, reverte a baixa automaticamente (G6).
- **Portal do cliente final:** continua futuro. O cliente final paga pelo QR/copia-e-cola dentro do PDF (F4 — sem link público).
- **Automação dos estágios 3 e 4:** Fase 5. Pagamento reverte estágio na leitura como já acontece com a baixa manual; confirmação de estágio duro não muda.
- **Segundo provedor:** interface preparada, integração só do Mercado Pago.

> **Como ler esta spec:** é a **versão final**, com as decisões **G1 a G7 fechadas por Carlos em 15/12/2026**, revisadas uma por vez. G2, G3, G4 e G7 fecharam como proposto; **G1, G5 e G6 fecharam com correção de Carlos** (Pix só até o vencimento; tolerância de R$ 1,00; estorno reverte a baixa sozinho). A automação continua sendo **job da plataforma para todos, sem interruptor do vendedor** (F1); o que é do vendedor é a conta no provedor e as credenciais dela.

> **Contexto que não mudou:** o LicenseManager é projeto pessoal, gratuito para quem usa, **não lançado, sem cliente real vendendo e sem público-alvo escolhido**. A única conta de provedor que existe é a sandbox pessoal de Carlos. E um risco novo desta fase: baixa automática errada estende licença de quem não pagou — por isso valor conferido, assinatura validada e repetição sem duplicar são requisitos, e divergência acima da tolerância de R$ 1,00 nunca baixa sozinha.

## 2. Decisões da Fase 4 — fechadas (G1 a G7)

Sete decisões que mudam comportamento, tela ou teste, revisadas por Carlos **uma por vez em 15/12/2026**. A numeração continua a série: D foi a Fase 1, E a Fase 2, F a Fase 3, **G é a Fase 4**. **7 de 7 decisões fechadas** — G1, G5 e G6 com correção de Carlos sobre a proposta.

| ID | Decisão | Classe | Decisão fechada (15/12/2026) |
|---|---|---|---|
| **G1** | Valor e validade do Pix: o QR nasce com que valor e expira quando, se o título vencer e os encargos entrarem? | Plataforma | **Correção de Carlos:** Pix válido só até o vencimento; depois, sem Pix — acerto manual com encargos |
| **G2** | Quando a cobrança Pix é criada — e o que acontece se o provedor falhar? | Plataforma | Junto com a fatura; falha não bloqueia fatura nem aviso, job tenta de novo |
| **G3** | Como o vendedor entrega as credenciais do provedor à plataforma? | Plataforma (UX) + vendedor fornece | Vendedor cola token e segredo do webhook em tela só do Administrador; criptografado, nunca exibido |
| **G4** | Quem manda na confirmação do pagamento: webhook ou consulta periódica? | Plataforma | Webhook é o caminho normal; conferência periódica é reserva; consulta manual na tela |
| **G5** | Pagamento que não casa (valor menor/maior, duplicado, título cancelado): baixa sozinho ou espera o vendedor? | Plataforma | **Correção de Carlos:** diferença de até R$ 1,00 (para menos ou para mais) baixa automático; acima disso, fila manual |
| **G6** | Estorno/devolução do Pix: a plataforma devolve, reverte a baixa sozinha, ou só registra? | Plataforma | **Correção de Carlos:** estorno confirmado reverte a baixa automaticamente; plataforma nunca movimenta dinheiro |
| **G7** | Teste e produção: como cada vendedor troca de ambiente sem misturar dinheiro de verdade com teste? | Escolha do vendedor (conta) + plataforma (trava) | Credenciais separadas por ambiente; produção só com token e segredo de produção cadastrados |

### G1 — Valor e validade do Pix quando o título atrasa

**Classe: decisão da plataforma.** Situação: na F4 ficou fechado que a fatura declara multa e juros e o cálculo é feito na hora do pagamento pelo banco/provedor — verdade para boleto. No Pix do Mercado Pago, porém, **o valor do QR é fixo na criação da cobrança**: quem paga, paga aquele valor exato. Título de R$ 270,00 vencendo em 10/02/2027, pago em 20/02, deve R$ 277,20 (multa R$ 5,40 + juros R$ 1,80). Se o QR nasceu em 31/01 com R$ 270,00 e continua válido, o cliente paga R$ 270,00 e sobram R$ 7,20 de divergência — todo mês, para todo atrasado.

- **Opção A — QR único com o valor do título, validade longa:** simples, mas pagamento atrasado sempre diverge e cai na fila manual (G5) ou perdoa encargos sem ninguém decidir.
- **Opção B — reemitir a cobrança a cada marco de aviso, com o total atualizado (proposta original, não escolhida):** o aviso de 11/02 (vencido) traria QR novo de R$ 275,49, e o de antes da suspensão, o total daquele dia.
- **Opção C — QR expira no vencimento (escolha de Carlos):** “o Pix só tem validade até o vencimento; depois do vencimento, sem Pix (acerto manual)”.

> **Decisão fechada — correção de Carlos** **Opção C:** a cobrança Pix nasce pelo valor do título com **validade só até o vencimento** (expira no fim do dia do vencimento, America/Sao_Paulo). **Depois do vencimento não há Pix nem reemissão**: o acerto do título vencido, com multa e juros, é manual (baixa manual ou renegociação — e a fatura substituta da renegociação, com vencimento futuro, nasce com Pix novo válido até o vencimento dela). Nos avisos de vencido/tolerância/antes da suspensão e em PDF baixado após o vencimento, o espaço do Pix **não mostra QR nem copia-e-cola pagável**: mostra que o Pix expirou no vencimento, o total atualizado com encargos e que o acerto é com o vendedor. Fatura emitida sob demanda para título já vencido também sai sem Pix. A regra declarada de multa/juros continua impressa (F4).

### G2 — Quando a cobrança nasce, e se o provedor estiver fora do ar

**Classe: decisão da plataforma.** Situação: a issue #298 pede a cobrança “ao gerar a fatura”. Mas gerar fatura é transação no banco da plataforma e criar cobrança é chamada de rede ao provedor — se o Mercado Pago estiver fora do ar às 00:30, o job da Fase 3 não pode travar título, fatura e aviso de todo mundo por causa disso. E vendedor sem credencial cadastrada simplesmente não tem Pix (critério da issue #297: fatura sai sem Pix, baixa manual).

**Exemplo:** em 31/01/2027 nascem título e fatura de fevereiro (R$ 270,00). O provedor responde erro. O aviso de 05/02 sai com o PDF **sem** QR — ou espera? Se a cobrança é tentada de novo pelo job no dia seguinte e nasce em 01/02, o aviso de 05/02 já leva o QR.

- **Opção A — tudo ou nada:** sem cobrança, sem fatura/aviso. Um provedor fora do ar vira cobrança parada para todos.
- **Opção B — cobrança é passo separado e repetível:** título e fatura nascem como hoje; a criação da cobrança é registrada como pendente e tentada de novo pelo job até conseguir ou até o título sair do caminho (pago/cancelado/renegociado). Aviso que sair antes leva PDF sem QR, com a falha na trilha e visível na tela.
- **Opção C — cobrança só sob demanda:** vendedor clica para gerar o Pix de cada fatura. Volta o toque manual que a Fase 3 eliminou.

> **Decisão fechada — como proposto** **Opção B:** cobrança criada junto com a fatura quando há credencial ativa, como passo separado e repetível sem duplicar (referência própria por título), com nova tentativa automática enquanto o título não venceu. Falha do provedor nunca bloqueia título, fatura ou aviso; fica registrada e visível. Sem credencial, fatura sai sem Pix e nada é tentado.

### G3 — Como o vendedor entrega as credenciais

**Classe: decisão da plataforma (experiência e segurança); as credenciais são do vendedor, da conta dele.** Situação: para cobrar na conta do vendedor, a plataforma precisa do Access Token da aplicação dele no Mercado Pago e do segredo do webhook. É uma chave que movimenta dinheiro na conta dele — o cuidado é o mesmo de senha: criptografada em repouso, nunca exibida de volta, nunca em log, nunca em resposta de API (critério da issue #297).

**Exemplo:** vendedor cria a aplicação no painel do Mercado Pago (como Carlos fez na sandbox), copia o Access Token e cola numa tela “Provedor Pix” do LicenseManager, visível só para AdministradorCliente. A plataforma testa a conexão na hora (consulta à API), guarda criptografado e daí em diante só mostra “credencial ativa desde 15/12, ambiente teste” — o valor nunca volta para a tela. Trocar a credencial é colar outra por cima; a antiga deixa de valer.

- **Opção A — vendedor cola token e segredo:** funciona com qualquer provedor, sem cadastro de plataforma no provedor. O vendedor precisa seguir um passo a passo no painel dele.
- **Opção B — “Conectar com Mercado Pago” (OAuth):** experiência melhor, mas exige a plataforma virar aplicação integradora aprovada, com fluxo de autorização e renovação de token — projeto dentro do projeto, sem cliente real ainda.

> **Decisão fechada — como proposto** **Opção A nesta fase:** colar token + segredo do webhook, tela só do AdministradorCliente, teste de conexão ao salvar, armazenamento criptografado (Data Protection, finalidade própria), nunca exibido/logado/devolvido. OAuth fica como evolução quando houver vendedor real pedindo. A tela mostra a URL do webhook da plataforma para o vendedor cadastrar no painel dele, com o passo a passo.

### G4 — Webhook manda, conferência é reserva

**Classe: decisão da plataforma.** Situação: há dois jeitos de saber que o Pix foi pago — o provedor avisar (webhook, segundos) ou a plataforma perguntar de tempos em tempos (conferência, 4.6). Webhook pode se perder (deploy, queda, URL errada no painel do vendedor); pergunta periódica sozinha deixaria o cliente esperando a licença liberar.

**Exemplo:** cliente paga R$ 270,00 às 10:00 de 10/02/2027. Com webhook, a baixa entra em segundos e a vigência estende na hora (critério da issue #300). Se o webhook se perder, a conferência da noite encontra a cobrança paga e baixa igual — sem duplicar, porque a trava contra duplicar é a mesma (índice título+transação).

- **Opção A — só webhook:** rápido, mas pagamento com webhook perdido só aparece quando alguém reclamar.
- **Opção B — webhook + conferência periódica de reserva:** a issue #301 já pede isso; a conferência consulta as cobranças abertas recentes de cada vendedor e concilia o que o webhook não trouxe.
- **Opção C — só conferência frequente:** simples de operar, mas “pagou e não liberou” vira o comportamento normal por minutos/horas.

> **Decisão fechada — como proposto** **Opção B:** webhook validado (assinatura + consulta ao provedor antes de qualquer efeito) é o caminho normal; job de conferência (diário, em lotes, respeitando a VM) é a reserva; e um botão “consultar agora” na tela para o vendedor forçar a consulta de uma cobrança. Os três caminhos deságuam na mesma rotina de conciliação, que pode repetir sem duplicar baixa.

### G5 — Pagamento que não casa: tolerância de R$ 1,00

**Classe: decisão da plataforma.** Situação: nem todo Pix que entra é o pagamento certo do título certo. Valor menor (pagou o QR antigo), valor maior (pagou duas vezes ou errou), duplicado (webhook repetido ou pagamento repetido), título já cancelado/renegociado/baixado à mão. Baixar automático no escuro estende licença sem o valor certo; ignorar some com dinheiro do vendedor.

**Exemplo:** título de R$ 270,00 vencido, total atualizado R$ 277,20. Entra Pix de R$ 270,00 (QR antigo). Isso está bem acima de uma diferença pequena: vai para a fila manual. Já uma diferença de centavos — pagou R$ 269,90 ou R$ 270,50 numa cobrança de R$ 270,00 — não vale uma ida à fila.

- **Opção A — só valor exato baixa automático (proposta original, não escolhida):** todo o resto iria à fila de conciliação manual (4.7).
- **Opção B — valor menor baixa parcial automático; maior/duplicado/cancelado vão à fila:** menos fila, mas a plataforma decide sozinha que pagamento menor era daquele título.
- **Opção C — tolerância pequena (escolha de Carlos, com o valor dele):** “aceita diferença pequena e baixa” — **até R$ 1,00, para menos ou para mais**.

> **Decisão fechada — correção de Carlos** **Tolerância de até R$ 1,00, para menos ou para mais:** cobrança de R$ 270,00 paga com R$ 269,90 ou R$ 270,50 **baixa automático e quita o título** — a baixa registra o valor realmente recebido com a decomposição juros → multa → principal (E3), a diferença é registrada na trilha e o saldo fecha (diferença absorvida, sem saldo residual nem crédito). Pagamento de R$ 268,99 (diferença de R$ 1,01) ou qualquer divergência maior entra na fila manual com as ações da issue #302, sem estender vigência e sem sumir — dinheiro recebido sempre aparece em algum lugar da tela do vendedor. Duplicado e Pix de título cancelado/renegociado/já baixado vão à fila independente do valor.

### G6 — Estorno e devolução: a plataforma não movimenta dinheiro

**Classe: decisão da plataforma.** Situação: Pix pago pode ser devolvido — vendedor devolve pelo painel dele, ou há contestação. O dinheiro sai da conta do vendedor, não da plataforma (que nunca o guardou). A pergunta é o que a plataforma faz com a baixa e a vigência quando isso acontece: reverter sozinha pode suspender um cliente que está em conversa com o vendedor; não fazer nada deixa licença estendida por pagamento que voltou.

**Exemplo:** cliente pagou R$ 270,00 em 10/02/2027, vigência estendeu até 18/03. Em 15/02 o vendedor devolve o Pix (cobrou errado). O provedor avisa o estorno. Se a plataforma reverte a baixa na hora, a vigência volta e a régua retoma de onde estava; se só registra, o vendedor confirma a reversão na tela de conciliação quando resolver com o cliente.

- **Opção A — só registra e põe na fila; vendedor confirma a reversão (proposta original, não escolhida).**
- **Opção B — reverte a baixa automaticamente ao saber do estorno (escolha de Carlos):** “reverte a baixa sozinho” — vigência e régua recalculam na hora.
- **Opção C — plataforma também devolve o dinheiro via API:** fora de escopo — movimentar dinheiro do vendedor é outro nível de responsabilidade e permissão.

> **Decisão fechada — correção de Carlos** **Opção B:** estorno/devolução **confirmado pelo provedor** (webhook validado ou conferência, com consulta ao provedor antes do efeito) **reverte a baixa automaticamente**, reusando o estorno de baixa que já existe: lançamento de estorno, vigência e estágio recalculados na leitura. O fato fica registrado na trilha e visível ao vendedor na fila de conciliação como item já revertido — ele fica sabendo pelo registro, sem precisar clicar. A plataforma nunca devolve nem movimenta dinheiro; quem devolve é o vendedor, na conta dele.

### G7 — Teste e produção sem misturar

**Classe: escolha do vendedor (qual conta/ambiente ele usa) com trava da plataforma.** Situação: cada vendedor tem, no provedor, credenciais de teste e de produção separadas — e segredo de webhook por ambiente. Cobrança de teste não recebe dinheiro de verdade; cobrança de produção com token de teste não nasce. Misturar os dois é o erro clássico: fatura real com QR de mentira, ou teste baixando título de verdade.

**Exemplo:** Carlos valida o marco de saída na sandbox dele (ambiente teste). Um vendedor futuro cadastra primeiro o token de teste, vê o QR nascer na fatura de um contrato de teste, depois cadastra token e segredo de produção e vira a chave do ambiente na conta dele. A partir daí, cobrança nova nasce em produção; cobrança de teste antiga continua marcada como teste e nunca baixa título.

- **Opção A — um ambiente por vendedor, chave na tela:** credenciais de teste e produção guardadas separadas; o ambiente ativo é um só, trocado pelo AdministradorCliente, com trilha.
- **Opção B — ambiente por contrato:** flexível, mas multiplica o jeito de errar.
- **Opção C — plataforma inteira em teste até “lançar”:** simples hoje (sem cliente real), mas prende o primeiro vendedor real a uma virada global.

> **Decisão fechada — como proposto** **Opção A:** ambiente é da conta do vendedor, um ativo por vez (teste **ou** produção), credenciais separadas por ambiente, troca só pelo AdministradorCliente com trilha e aviso claro na tela (“ambiente de teste — cobranças não recebem dinheiro de verdade”). Produção só ativa com token e segredo de produção cadastrados e conexão testada com sucesso.

## 3. Requisitos por tarefa

Cada requisito amarra a tarefa do cronograma e o critério de aceite da issue, citado como está. “Aceite” é o que precisa ser verdade em tela ou em teste. Valores, prazos e marcos vêm das regras já fechadas (E3, F1–F3) e das decisões G1–G7 fechadas em 15/12/2026 — nenhuma constante nova espalhada pelo código.

### 4.1 — Camada de integração com o provedor (issue #296)

**Critério da issue:** “Cobrança de teste criada e consultada pela API do provedor a partir do LicenseManager.”

- Interface de provedor na camada de aplicação (criar cobrança, consultar cobrança, cancelar cobrança, validar assinatura de webhook), com implementação Mercado Pago (API de Orders) atrás dela. Nenhum tipo do provedor vaza para domínio, tela ou teste de regra.
- Ambientes de teste e produção separados na configuração da credencial (G7); a mesma chamada muda só pela credencial usada.
- Chamadas com timeout, chave de idempotência (repetir a chamada sem duplicar a cobrança) do provedor e erro traduzido para linguagem da plataforma — falha de rede/provedor nunca vira exceção crua na tela nem derruba job.
- Referência própria da plataforma em toda cobrança (`external_reference`), ligando provedor ↔ título/fatura sem depender de texto livre.

### 4.2 — Credenciais do vendedor criptografadas (issue #297)

**Critério da issue:** “Nenhuma credencial aparece em tela, log ou resposta de API; sem credencial ativa, a fatura sai sem Pix e a baixa volta a ser manual.”

- Access Token e segredo do webhook por vendedor e por ambiente, criptografados em repouso (Data Protection, finalidade própria), separados por conta — credencial de um vendedor nunca é usada em cobrança de outro.
- Salvar, substituir e remover credencial só pelo AdministradorCliente, com teste de conexão ao salvar e trilha de quem/quando (sem o valor).
- Nenhuma tela, log, resposta de API ou trilha contém o valor da credencial — só estado (ativa/inativa, ambiente, desde quando).
- Sem credencial ativa: fatura e avisos saem sem Pix, baixa continua manual, e nada quebra (G2).

### 4.3 — Cobrança Pix ao gerar a fatura (issue #298)

**Critério da issue:** “Fatura de teste exibe QR e copia e cola pagáveis na conta do vendedor — o dinheiro não passa pela plataforma, que não guarda dado de cartão.”

- Cobrança criada junto com a fatura (G2) pelo valor do título, **válida só até o vencimento** (G1), com referência e txid/identificador próprios, QR Code e copia-e-cola embutidos no PDF, no espaço reservado desde a 3.5.
- Uma cobrança por título, sem reemissão: vencido o título, o Pix expira e o acerto é manual (G1); cobrança de título pago, cancelado ou renegociado é cancelada/expirada e nunca aparece como pagável em PDF novo. Fatura substituta de renegociação, com vencimento futuro, nasce com Pix novo válido até o vencimento dela.
- PDF de aviso após o vencimento, ou baixado depois dele, **não mostra QR nem copia-e-cola pagável**: mostra o Pix expirado no vencimento, o total atualizado com encargos e o acerto manual com o vendedor (G1).
- Valor da cobrança fotografado com a composição que o gerou (principal/multa/juros), para a conferência da baixa (4.5) e da fila (4.7).

### 4.4 — Webhook com assinatura e repetição sem duplicar (issue #299)

**Critério da issue:** “O mesmo evento enviado 2 vezes baixa o título 1 vez só; evento com assinatura inválida é rejeitado e registrado.”

- Endpoint público único de webhook por provedor — o **único** endpoint público novo da fase (a F4 continua valendo: sem link público de fatura). Sem sessão de usuário; a autenticação é a assinatura do provedor.
- Assinatura validada com o segredo do vendedor/ambiente dono da cobrança (HMAC-SHA256, cabeçalho `x-signature` no Mercado Pago), comparação em tempo constante. Assinatura inválida: rejeitado, registrado na trilha/log de segurança, nenhuma baixa.
- Notificação traz só o id do recurso: o detalhe (valor, status, pagador) é consultado na API do provedor com a credencial do vendedor antes de qualquer efeito — nunca confiar no corpo do webhook para valor.
- Repetir sem duplicar, em duas camadas: evento repetido não reprocessa; baixa repetida é barrada pelo índice (título, id da transação do provedor) que existe desde a V012.
- Resposta rápida ao provedor e processamento sem travar a requisição além do necessário; erro interno não vira baixa parcial.

### 4.5 — Baixa automática a partir do webhook (issue #300)

**Critério da issue:** “Pagamento de teste confirmado aparece como baixa em segundos, com a vigência estendida em 1 período e a origem ‘automática’ na trilha.”

- Pagamento confirmado e valor conferido com tolerância de até R$ 1,00 para menos ou para mais (G5): baixa registrada pelo mesmo caminho da baixa manual, pelo valor realmente recebido, com decomposição juros → multa → principal (E3), diferença registrada na trilha e saldo fechado, forma de recebimento Pix automático, id da transação do provedor e origem automática na trilha.
- Quitação estende a vigência em exatamente 1 período pela política do contrato (0.2) e reverte o estágio na leitura (E1) — suspensão cai sem clique.
- Valor divergente além de R$ 1,00 não baixa: vai para a fila de conciliação (4.7) com o motivo (G5). Estorno confirmado depois reverte a baixa automaticamente (G6).
- Baixa automática nunca acontece em ambiente de teste sobre título de produção, nem o contrário (G7).

### 4.6 — Conferência periódica com o provedor (issue #301)

**Critério da issue:** “Pagamento feito com o webhook desligado em teste é conciliado pela conferência, sem baixa duplicada.”

- Job diário (padrão Hangfire, lotes, VM de 951 MB) consulta as cobranças abertas recentes de cada vendedor com credencial ativa e concilia pela mesma rotina do webhook (G4), inclusive detectando estorno e revertendo a baixa (G6).
- Cobrança expirada/cancelada no provedor é marcada como tal; cobrança paga sem webhook baixa igual; nada duplica. Cobrança vencida sem pagamento expira — sem reemissão (G1).
- Falha de um vendedor/provedor não bloqueia os outros; resultado do job registrado.

### 4.7 — Tela de conciliação manual (issue #302)

**Critério da issue:** “Cada divergência lista as ações possíveis com registro na trilha: vincular ao título certo, baixar parcial mantendo o saldo, virar crédito para o título seguinte ou devolver e cancelar a baixa. Baixa parcial não estende a licença até o saldo quitar ou haver acordo registrado.”

- Fila de divergências do vendedor: sem referência, valor menor, valor maior, duplicado, Pix de título cancelado/renegociado/já baixado — e o estorno (G6) como item já revertido automaticamente, para o vendedor ver — cada item com valor, data, pagador quando o provedor informa, cobrança e título relacionados.
- Ações por item, com papéis D7 e trilha de quem/quando/motivo: vincular ao título certo, baixar parcial mantendo saldo, registrar crédito para o título seguinte, marcar como devolvido/cancelar a baixa.
- Baixa parcial não estende vigência até o saldo quitar ou haver acordo (renegociação) registrado — regra que já vale desde a Fase 1.
- Item resolvido sai da fila e continua consultável no histórico; dinheiro recebido nunca some da tela sem resolução registrada.

## 4. Desenho

### 4.1 Camada de provedor

Interface na aplicação com operações mínimas — criar cobrança, consultar, cancelar, validar assinatura — e implementação Mercado Pago usando a API de Orders (`POST /v1/orders`, consulta por id, cancelamento), com `external_reference` próprio (até 64 caracteres) e `expiration_time` no fim do dia do vencimento (G1). HTTP com timeout e chave de idempotência (repetir a chamada sem duplicar a cobrança); erros do provedor traduzidos. Teste de regra usa dublê do provedor; o caminho real é provado na sandbox (marco de saída), nunca com dinheiro de verdade em CI.

### 4.2 Credenciais

Tabela de credencial por vendedor e ambiente: token e segredo do webhook criptografados com Data Protection (finalidade própria, mesmo padrão do TOTP), estado, quem cadastrou e quando. Descriptografia só no momento da chamada/validacão, em memória, sem log. A chave de proteção continua sendo a da plataforma — backup da chave é pré-requisito operacional já conhecido (se a chave se perde, credencial e TOTP ficam ilegíveis e o vendedor recadastra).

### 4.3 Cobrança: ciclo de vida

Tabela de cobrança ligada a título e fatura: referência própria, id no provedor, txid/identificador, valor e composição fotografados, QR/copia-e-cola, validade até o vencimento, estado (pendente, paga, expirada, cancelada, divergente), ambiente e trilha. Uma cobrança por título, sem reemissão após o vencimento (G1). O PDF embute QR/copia-e-cola no espaço reservado enquanto o Pix está válido; após o vencimento, o espaço mostra o Pix expirado, o total atualizado com encargos e o acerto manual — nunca QR morto como se fosse pagável.

### 4.4 Webhook e conciliação

Endpoint público de webhook valida assinatura com o segredo do dono da cobrança, registra o evento (evento repetido não reprocessa) e dispara a rotina de conciliação: consulta o recurso no provedor, confere valor e estado, e decide — baixa automática (valor exato ou dentro da tolerância de R$ 1,00, G5), reversão automática de baixa (estorno confirmado, G6), fila manual (divergência maior) ou nada (evento sem pagamento). Conferência periódica (4.6) e botão de consulta chamam a mesma rotina. A baixa usa o caminho existente, com id da transação do provedor gravado — o índice único da V012 é a última trava contra duplicidade.

### 4.5 Migração aditiva proposta (V026)

- Tabela `credencial_provedor`: vendedor, provedor, ambiente (teste/produção), token e segredo criptografados, estado, criado/atualizado por e em. Unicidade (vendedor, provedor, ambiente).
- Tabela `cobranca_pix`: vendedor, título, fatura, referência, id do provedor, txid, valor/composição fotografados, copia-e-cola, validade, estado, ambiente. Unicidade da referência; uma cobrança por título.
- Tabela `evento_provedor`: webhook/conferência recebidos, assinatura válida ou não, resultado da conciliação — idempotência e auditoria.
- Fila de conciliação como estado/registro próprio ligado à cobrança e ao título, com resolução e trilha.
- Aditiva, com rollback documentado, sem tocar licença, contrato, título, fatura ou baixa existentes. Numeração V026 é proposta — confirmar a próxima livre na implementação (V025 foi a última da Fase 3).

### 4.6 Endpoints e telas

- Vendedor (papéis D7, módulo desligado = 404 sem vazar): tela **Provedor Pix** (credenciais por ambiente, teste de conexão, URL do webhook e passo a passo — só AdministradorCliente), cobrança vigente no detalhe da fatura/título com consulta manual, tela **Conciliação** com a fila e as ações da 4.7.
- Público: **só o webhook do provedor**, autenticado por assinatura. Nenhum link público de fatura (F4).
- Financeiro ganha os itens Provedor Pix e Conciliação no menu, visíveis só com o módulo ligado.

### 4.7 Trilha de auditoria

Eventos novos na trilha existente, com origem (automática/manual): credencial cadastrada/substituída/removida e ambiente trocado (sem valores), cobrança criada/cancelada/expirada, webhook recebido/rejeitado, baixa automática (com a diferença quando dentro da tolerância), divergência registrada e resolvida, estorno detectado e baixa revertida automaticamente. Sem trilha, a tarefa não está pronta.

## 5. Testes

Bateria T4.x com PostgreSQL real nos caminhos de produção, provedor por dublê fiel à API de Orders (respostas gravadas da documentação/sandbox), asserções tipadas, nenhum Skip nos testes-chave, datas determinísticas. CI nunca chama o provedor de verdade nem movimenta dinheiro; o ponta a ponta real é o marco de saída na sandbox de Carlos.

| Teste | Cobre |
|---|---|
| **T4.1.1** | Cobrança de teste criada e consultada pela camada de provedor (dublê), com referência própria; erro do provedor traduzido sem derrubar o chamador (issue #296). |
| **T4.2.1** | Credencial salva criptografada e nunca devolvida em tela/API/log; isolamento entre vendedores; sem credencial, fatura sem Pix e baixa manual (issue #297). |
| **T4.3.1** | Fatura com QR e copia-e-cola válidos até o vencimento no PDF; após o vencimento, aviso/PDF sem QR pagável, com total atualizado e acerto manual; título pago/cancelado sem QR pagável (G1, issue #298). |
| **T4.4.1** | Mesmo webhook 2 vezes baixa 1 vez; assinatura inválida rejeitada e registrada; valor vem da consulta ao provedor, não do corpo do webhook (issue #299). |
| **T4.5.1** | Pagamento exato baixa com decomposição, estende 1 período, reverte estágio, origem automática na trilha; R$ 269,90 e R$ 270,50 numa cobrança de R$ 270,00 baixam e quitam com a diferença na trilha; R$ 268,99 não baixa e vai à fila (G5, issue #300). Estorno confirmado reverte a baixa e recalcula vigência/estágio (G6). |
| **T4.6.1** | Pagamento sem webhook é conciliado pela conferência, sem duplicar; falha de um vendedor não bloqueia os outros (issue #301). |
| **T4.7.1** | Cada divergência (menor, maior, duplicado, cancelado, estorno) entra na fila e cada ação resolve com trilha; baixa parcial não estende vigência (issue #302). |
| **T4.8.1** | **Marco de saída:** na sandbox, fatura Pix de teste paga ponta a ponta — QR, pagamento, webhook, baixa, licença estendida — mais duplicidade forçada e divergência de valor forçada, provando repetição sem duplicar e fila manual. |

Módulo desligado e isolamento entre vendedores provados em cada endpoint novo; webhook é o único endpoint público e rejeita assinatura inválida; ambiente de teste nunca baixa título de produção (G7).

## 6. Ambiguidades e conflitos para Carlos ver

- **A1 — F4 × Pix de valor fixo: resolvida pela G1.** “Cálculo na hora do pagamento pelo banco” vale para boleto; no Pix o valor do QR é fixo na criação. Carlos fechou: Pix válido só até o vencimento; depois, acerto manual com encargos — sem reemissão.
- **A2 — Pagador no Pix:** a API pode exigir dados do pagador (e-mail do cliente final já existe desde a V001). Confirmar na implementação o mínimo exigido e não enviar dado além do necessário.
- **A3 — QR no PDF:** gerar a imagem do QR a partir da string EMV exige biblioteca de QR leve, no mesmo espírito do PDFsharp fixado — escolher na 4.3 com licença verificada, sem dependência nativa pesada.
- **A4 — Webhook do vendedor:** cada vendedor cadastra a URL da plataforma na aplicação dele e entrega o segredo (G3). Se ele errar a URL, a conferência (4.6) é a rede de proteção — e a tela precisa mostrar “último webhook recebido” para o erro aparecer.
- **A5 — Taxas do provedor:** o valor que cai na conta do vendedor pode ser líquido de taxa. A baixa é pelo valor da cobrança (o que o cliente pagou), não pelo líquido — registrar a taxa quando o provedor informar, sem inventar.
- **A6 — Crédito para o título seguinte (4.7):** a issue pede a ação; o desenho do crédito (onde guarda, como abate o próximo título) é detalhe da tarefa 4.7, sem virar conta-corrente do cliente final.

## 7. Riscos da fase

- **Baixa automática errada:** estende licença sem pagamento certo. Mitigação: assinatura validada, valor consultado no provedor e conferido, trava contra duplicar no banco, divergência acima de R$ 1,00 na fila (G5).
- **Credencial vazada:** token do vendedor movimenta dinheiro na conta dele. Mitigação: criptografia em repouso, nunca exibida/logada, tela só do Administrador, rotação por substituição (G3).
- **Webhook falso ou repetido:** endpoint público é alvo. Mitigação: HMAC com segredo por vendedor/ambiente, comparação em tempo constante, repetição sem duplicar evento nem baixa, registro de rejeição. Estorno falso não reverte nada: a reversão automática (G6) só acontece com estorno confirmado na consulta ao provedor.
- **Provedor fora do ar ou mudando a API:** cobrança e confirmação param. Mitigação: fatura/aviso não bloqueiam (G2), conferência de reserva (G4), interface isolando o provedor.
- **Ambiente trocado:** QR de teste em fatura real, ou teste baixando título real. Mitigação: ambiente único por vendedor, trava de produção e marcação em toda cobrança (G7).

## 8. Marco de saída da Fase 4

> **Marco de saída (cronograma)** Pagar uma fatura Pix de teste ponta a ponta — QR, pagamento, webhook, baixa, licença estendida — e forçar uma duplicidade e uma divergência de valor para ver a repetição sem duplicar e a fila manual funcionando. Provado pelo T4.8.1 na sandbox do Mercado Pago, com trilha completa do ciclo.

- ☑ Decisões G1 a G7 fechadas por Carlos em 15/12/2026, uma por vez, e registradas nesta spec
- ☐ Requisitos 4.1 a 4.7 contra as issues #296 a #302, um PR por tarefa (ou grupo), merge de Carlos
- ☐ Desenho entregue: camada de provedor (Mercado Pago primeiro), credenciais criptografadas, cobrança no PDF, webhook assinado que pode repetir sem duplicar, baixa automática, conferência de reserva, fila de conciliação, papéis D7
- ☐ Bateria T4.x verde nos dois runs de CI, integração executando, nenhum Skip nos testes-chave
- ☐ Dinheiro direto na conta do vendedor; plataforma sem guardar dinheiro nem dado de cartão

## 9. Próximos passos

1. Decisões **G1 a G7** revisadas e fechadas por Carlos em 15/12/2026 (G1, G5 e G6 com correção dele).
1. Spec final subida para `docs/` do repositório (PR só de documentação).
1. Implementação tarefa a tarefa (4.1 a 4.7), um PR por tarefa com `Close #número`, CI verde nos dois runs e merge de Carlos — ritmo das fases anteriores, começando só com o ok de Carlos. O marco de saída usa a sandbox já existente.

