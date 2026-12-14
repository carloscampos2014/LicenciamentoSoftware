# Spec da Fase 3 — Automação de Cobrança e Faturas

**LicenseManager · Módulo Financeiro de Licenças · Spec-Driven Development**

O ciclo gira sozinho no caminho normal: o título do próximo período nasce com antecedência, cada título vira uma fatura em PDF e os avisos saem nos marcos da régua com o PDF anexado — sempre com a data exata do próximo estágio. O vendedor só intervém para confirmar estágios duros e renegociar.

| Base | Cronograma | Status |
| --- | --- | --- |
| Planejamento (PR #267), specs das Fases 0–2 (PRs #309, #311, #319; Fases 0–2 concluídas, Fase 2 fechada em 13/12/2026) | Fase 3, tarefas 3.1 a 3.6 — issues #290 a #295 | 7 de 7 decisões fechadas em 14/12/2026 |

## 1. Contexto e objetivo

As Fases 0 a 2 estão em produção: contrato sobre licença existente, título com valor fotografado, baixa manual e estorno com vigência derivada, régua de inadimplência calculada na leitura (estágios 0 a 5, E1), encargos abertos com decomposição, validação devolvendo estágio e prazo, confirmação do vendedor nos estágios duros (sugestão manual, E2), renegociação nas três formas e tela de Inadimplência. Conta nova nasce com o módulo financeiro ligado (V018). O que ainda é manual: **gerar o título seguinte** (botão, um período por vez — D3), **avisar o cliente final** (ninguém é avisado pelo sistema) e **apresentar a cobrança** (não existe fatura).

**Objetivo da Fase 3:** um contrato roda um ciclo completo sem toque manual — título gerado, fatura emitida e avisos enviados (marco de saída do cronograma). A automação é **job automático da plataforma, para todos os contratos, sem interruptor do vendedor** (decisão F1, correção de Carlos em 14/12/2026 — supera para os jobs desta fase a regra do cronograma “nada automático sem flag”: quem controla é a plataforma, não o cliente). É idempotente (rodar o job duas vezes não duplica título, fatura nem aviso) e toda ação automática grava trilha com origem “automática”.

**Modelo de cobrança: pré-pago (modelo Netflix)**, como registrado na Fase 0. É por isso que o título nasce *antes* do vencimento: ele cobra o período que vai acontecer, e a fatura chega ao cliente final com tempo de pagar antes de a régua apertar.

### O que já existe e a Fase 3 reaproveita

- **Jobs agendados:** Hangfire + `IScheduledJob`/`JobScheduler` já rodam na API (ex.: `NotificarExpiracaoJob`, `ExpirarLicencasPeriodoJob`). Geração automática e avisos entram como jobs novos nesse padrão — sem infraestrutura nova, respeitando a VM de 951 MB de RAM (varredura em lotes, sem carregar a carteira inteira em memória).
- **E-mail:** MailKit com SMTP configurado na plataforma (`EmailSettings`: host, usuário, remetente único da plataforma). Quem envia é a plataforma, com nome de exibição e responder-para do vendedor (decisão F3) — não existe SMTP por vendedor nesta fase.
- **E-mail do cliente final:** `cliente_final.email` já existe e é obrigatório desde a V001. O destinatário do aviso/fatura não precisa de cadastro novo; o que falta é o vendedor poder corrigir esse e-mail e registrar opt-out (F3).
- **Idempotência do título:** a unicidade (contrato, período) da Fase 1 já impede título duplicado do mesmo período, venha ele do botão ou do job. A Fase 3 estende o mesmo princípio para fatura e aviso.
- **PDF:** não há biblioteca de PDF no projeto hoje. Gerar o PDF da fatura exige escolher uma leve, gerando sob demanda sem guardar arquivo (F6).

### Fora de escopo desta fase

- **Pix e conciliação:** cobrança Pix, QR Code, webhook e baixa automática são a Fase 4. A fatura da Fase 3 nasce **preparada** para receber o QR/copia-e-cola **dentro do PDF** depois (espaço e campos reservados no desenho), mas sem integração com provedor agora — baixa continua manual.
- **Automação dos estágios 3 e 4:** restrito e suspenso automáticos são a Fase 5, atrás de flag própria. Nesta fase, 3 a 5 continuam com confirmação do vendedor (E2); a tarefa 3.2 automatiza só 1 e 2.
- **Portal do cliente final:** implementação futura, fora do módulo agora. O cliente final recebe avisos por e-mail com a fatura em PDF anexada, ou o PDF pelas mãos do vendedor (ex.: WhatsApp) — sem conta no LicenseManager e **sem link público** (decisão F4).
- **Emissão fiscal:** fatura de cobrança não é nota fiscal. NF-e/NFS-e/recibo continua no sistema do vendedor; a plataforma só registra a referência (3.6).
- **Outros canais de aviso:** WhatsApp/SMS não entram nesta fase; o canal automático é e-mail com PDF anexado; o vendedor pode baixar o PDF e enviar manualmente por qualquer canal dele.

> **Como ler esta spec:** as decisões **F1 a F7** foram **fechadas por Carlos em 14/12/2026**, uma por vez, com duas correções dele que mudam o desenho: **(F1)** as automações não são controladas pelo cliente — são **jobs automáticos da plataforma para todos**, sem interruptor do vendedor; **(F4)** não há link público — a fatura vai como **PDF anexado** ao e-mail de aviso (ou baixado pelo vendedor), declarando multa e juros, com o cálculo feito na hora do pagamento pelo banco/provedor. O que continua escolha do vendedor é a antecedência da geração, entre **10 e 5 dias** (F2). Em toda regra o ator está nomeado: **a plataforma gera, fatura, avisa e devolve status; o vendedor confirma estágios duros, renegocia e pode baixar o PDF; o cliente final só recebe e paga** (pagamento, nesta fase, fora da plataforma).

> **Contexto que não mudou:** o LicenseManager é projeto pessoal, gratuito para quem usa, **não lançado, sem cliente real vendendo, sem público-alvo escolhido e sem nenhuma conta no banco**. Antecedências, marcos de aviso e textos são sugestões de mercado pré-selecionadas para o vendedor ajustar — não validados com cliente real. E um risco novo desta fase: aviso automático errado (valor, data ou destinatário) chega ao cliente final sem ninguém revisar — por isso idempotência e trilha completa são requisitos, não enfeite — e, como não há interruptor do vendedor (F1), a correção de um aviso errado é pela plataforma.

## 2. Decisões da Fase 3 — fechadas (F1 a F7)

Sete decisões que mudam comportamento, tela ou teste, revisadas por Carlos **uma por vez em 14/12/2026** — **7 de 7 fechadas**. A numeração continua a série das fases anteriores com nova letra: D foi a Fase 1, E a Fase 2, **F é a Fase 3**. Duas correções de Carlos mudaram as propostas originais e estão registradas como decisão: **F1** (automação é job da plataforma, não escolha do vendedor) e **F4** (sem link público; fatura é PDF anexado).
| ID | Decisão | Classe | Fechado em 14/12/2026 |
| --- | --- | --- | --- |
| **F1** | Automação (gerar título + avisos) nasce ligada ou desligada? | Plataforma (correção de Carlos) | Jobs automáticos da plataforma para todos, sem interruptor do vendedor |
| **F2** | Com quanta antecedência o título seguinte nasce — e o que o job nunca gera? | Escolha do vendedor | Vendedor escolhe entre 10 e 5 dias (10 pré-selecionado); um período por vez; compra única fora |
| **F3** | Avisos: em quais marcos, por qual canal e com remetente de quem? | Plataforma | Marcos fixos do job; e-mail da plataforma com nome e responder-para do vendedor, PDF anexado |
| **F4** | Como a fatura chega ao cliente final? | Plataforma (correção de Carlos) | Sem link público: PDF anexado ao e-mail; vendedor pode baixar e enviar (ex.: WhatsApp) |
| **F5** | Numeração da fatura e fatura substituta: como numerar? | Plataforma | Mês/ano/CNPJ do vendedor/sequência contínua; substituta ganha número novo ligado ao anterior |
| **F6** | PDF da fatura: gerar na hora ou guardar arquivo? | Plataforma | Gerar sob demanda a partir da fotografia da fatura, sem guardar arquivo |
| **F7** | Estágios 1 e 2 “automáticos” e o aviso prévio em dia útil: o que muda de verdade? | Plataforma | Transição registrada e avisada pelo job; efeito não adia por falha de e-mail, só pelo adiamento da E7 |

### F1 — Automação é job da plataforma, não escolha do vendedor

**Classe: decisão da plataforma (correção de Carlos, 14/12/2026).** A proposta original tratava geração e avisos como interruptores do vendedor. Carlos corrigiu: *“essas automações não são controladas pelo cliente, são jobs automáticos”* — e confirmou o alcance: **geração do título e avisos, os dois, para todos os contratos, sem o vendedor poder desligar nenhum**. Isso supera, para os jobs desta fase, a regra do cronograma “nada automático sem flag”: a flag do módulo financeiro continua existindo (conta nova nasce com ele ligado, V018), mas dentro do módulo a automação não é configurável pelo vendedor.

**Exemplo:** contrato mensal de R$ 270,00, vencimento dia 10, antecedência de 10 dias: em 31/01/2027 o título de fevereiro nasce sozinho, a fatura é emitida e o aviso sai com o PDF anexado — sem o vendedor lembrar e sem ele ter ligado nada. Contrato que já existia antes da Fase 3 entra no mesmo regime no deploy; não há período de “só quem ligou”.

> **Fechado:** Jobs automáticos da plataforma para todos os contratos do módulo financeiro: geração do título (3.1), detecção de estágios 1/2 (3.2) e avisos nos marcos (3.3) rodam sem interruptor do vendedor. Não existe configuração de automação na tela do vendedor nesta fase.

### F2 — Antecedência da geração: vendedor escolhe entre 10 e 5 dias

**Classe: escolha do vendedor no contrato.** Carlos fechou as opções em duas: **10 ou 5 dias** de antecedência, com **10 pré-selecionado** — não é número livre nem zero. O restante como proposto: o job gera **um período por vez**, só o seguinte ao último gerado, com vencimento no dia do contrato (o botão manual continua permitindo vencimento escolhido, D3 — quem gerou à mão não é sobrescrito).

**Exemplo:** mensal, vencimento dia 10, antecedência de 10 dias: em 31/01/2027 nasce o título que vence em 10/02, com fatura. Com 5 dias, nasce em 05/02. Se o vendedor já tinha gerado esse título pelo botão em 25/01, o job não duplica (unicidade contrato+período) nem gera o de março adiantado. Se o título de janeiro está vencido e sem pagamento, fevereiro nasce mesmo assim — a dívida acumula visível, e a régua continua mandando pelo título mais antigo (A4 da Fase 2).

> **Fechado:** Antecedência de **10 ou 5 dias**, escolha do vendedor no contrato, 10 pré-selecionado. Nunca gera: compra única (parcelas já nascem todas na venda, D2/D3), contrato cancelado/encerrado, período já existente. Inadimplência **não** bloqueia a geração. Redução de quantidade pendente é aplicada na geração automática igual à manual (1.5). Rodar o job duas vezes no mesmo dia é no-op provado em teste (critério da issue #290).

### F3 — Avisos: marcos fixos do job, e-mail da plataforma em nome do vendedor

**Classe: decisão da plataforma** (segue a correção da F1: marco não é ligável/desligável pelo vendedor). Marcos fixos: **5 dias antes do vencimento, no dia, vencido/tolerância e antes da suspensão** — sempre com a data exata do próximo estágio, como manda a issue #292. O canal automático é e-mail, enviado pela plataforma com nome de exibição “<Vendedor> via LicenseManager” e *responder-para* no e-mail do vendedor; SMTP próprio do vendedor fica como evolução junto das credenciais da Fase 4, se houver demanda real. A fatura em PDF vai **anexada** ao aviso (F4).

**Exemplo:** título de R$ 270,00 vencendo em 10/02/2027. Avisos: 05/02 (faltam 5 dias, PDF anexado), 10/02 (vence hoje), 11/02 vencido/tolerância (multa e juros passam a contar; restrição em 16/02) e, no restrito, o aviso formal com o total atualizado e “suspensão em 25/02” (X = 15 dias). Todo aviso leva valor (atualizado com encargos quando vencido), vencimento e data exata do próximo estágio.

> **Fechado:** Marcos fixos do job, e-mail da plataforma com nome e responder-para do vendedor, PDF da fatura anexado. **LGPD:** aviso de cobrança é execução do contrato entre vendedor e cliente final — a plataforma envia *em nome do vendedor*, para o e-mail que ele cadastrou; o vendedor pode corrigir o e-mail e registrar opt-out por cliente final, e opt-out suprime o aviso automático (nunca impede o vendedor de baixar o PDF e enviar pelos canais dele). Falha de envio fica na trilha com motivo e não é reenviada em loop.

### F4 — Sem link público: a fatura é PDF anexado

**Classe: decisão da plataforma (correção de Carlos, 14/12/2026).** A proposta original era link público protegido por token. Carlos perguntou se não era possível enviar o arquivo PDF no lugar do link — e fechou: **só PDF, sem link público**. O raciocínio dele: fatura de verdade já declara a regra de encargos (“após o vencimento, multa de X% e juros de Y% ao mês”) e **o cálculo do total é feito na hora do pagamento pelo banco/provedor** — o PDF não precisa estar “atualizado”, precisa declarar a regra configurada no contrato. Sem página pública, some toda a superfície de vazamento (token, hash, revogação, limite de requisições).

**Exemplo:** em 31/01/2027 o aviso sai com a fatura de fevereiro em PDF anexado: R$ 270,00, vencimento 10/02, “após o vencimento, multa de 2% e juros de 1% ao mês”. O cliente final paga em 20/02; quem calcula os R$ 277,20 é o banco/provedor na hora do pagamento. Se o vendedor preferir, baixa o mesmo PDF na tela e manda pelo WhatsApp.

> **Fechado:** Nenhum link público e nenhum endpoint público novo. Entrega: **PDF anexado** ao e-mail de aviso (F3) e **download pelo vendedor** na tela para envio manual. **Desvio registrado:** a issue #294 pedia entrega por link; esta decisão a substitui — o critério “sem conta no LicenseManager” continua atendido, porque PDF não pede login. Na Fase 4, o Pix (QR e copia-e-cola) entra **dentro do PDF**.

### F5 — Numeração: mês/ano/CNPJ do vendedor/sequência contínua

**Classe: decisão da plataforma.** Carlos definiu o formato: **mês/ano/CNPJ do vendedor/sequência**, com a sequência **contínua** (não reinicia no mês nem no ano) — o número já diz de quem é a fatura e de quando. Renegociação ou cancelamento gera **fatura substituta** com número novo ligado ao anterior; a original nunca é editada por cima. Título antigo sem fatura ganha fatura sob demanda pela tela, sem geração retroativa em massa no deploy.

**Exemplo:** fatura `02/2027/12345678000190/00042` do título de fevereiro (R$ 270,00). Cliente atrasa e renegocia em 20/02: acordo de R$ 277,20, fatura substituta `02/2027/12345678000190/00043` ligada à anterior, que passa a constar como “renegociada — substituída pela …/00043”. No mês seguinte a sequência continua: `03/2027/12345678000190/00044`.

> **Fechado:** Formato **mês/ano/documento do vendedor/sequência contínua**, atribuído na emissão em transação, com unicidade (vendedor, sequência) no banco. Substituta ganha número novo e guarda `fatura_origem_id`; a original fica imutável e só muda o status exibido. O documento usado é o **documento cadastrado do vendedor** (CNPJ; se o vendedor for pessoa física, o CPF cadastrado — ver ambiguidade A7).

### F6 — PDF gerado na hora, sem guardar arquivo

**Classe: decisão da plataforma.** Não há biblioteca de PDF no projeto e a VM tem 951 MB de RAM compartilhados. Fechado como proposto: o PDF é gerado **sob demanda** a cada anexo/download, a partir da fotografia gravada da fatura, **sem guardar arquivo** — zero disco, nada a mais para backup. Biblioteca .NET leve e sem dependência nativa pesada, escolhida na tarefa 3.4 com teste de memória; geração é por requisição/envio, nunca em lote no job.

**Exemplo:** fatura emitida em 31/01/2027 com R$ 270,00. O PDF anexado ao aviso de 05/02 e o PDF que o vendedor baixa em 20/02 mostram a mesma fotografia: valor, vencimento e a regra declarada de multa/juros (F4). O status no momento da geração pode constar (emitida/vencida/paga), mas sem promessa de atualização ao vivo — documento emitido não se reescreve.

> **Fechado:** PDF sob demanda da fotografia imutável da fatura (itens, valores, vencimento, regra de encargos, referência fiscal se houver, espaço reservado ao Pix da Fase 4), sem arquivo guardado.

### F7 — Estágios 1 e 2 automáticos; aviso prévio tentado, efeito não adia por falha

**Classe: decisão da plataforma.** Desde a E1 o estágio é **calculado na leitura** — vencido (1) e tolerância (2) já “mudam sozinhos” sem job, e o efeito do estágio 2 (recusar instalação nova e ampliação) já vale desde a Fase 2. O que a 3.2 entrega é o que falta ao cálculo: o job diário **detecta a transição** para 1 e 2, grava na trilha com origem automática e dispara o aviso do marco — sem confirmação, respeitando o modo da E2 para 3 a 5 (que não muda). Quanto ao aviso prévio em dia útil da issue #292: o job garante **tentar em dia útil antes** do estágio restritivo (antecipa o aviso se o marco cair em fim de semana/feriado) e registra sucesso/falha; o **efeito não adia** por falha de e-mail — quem adia efeito é só o adiamento de fim de semana/feriado da E7, se o vendedor ligou.

**Exemplo:** suspensão calculada para segunda, 01/03/2027; o aviso “antes da suspensão” sai na sexta, 26/02, mas o e-mail do cliente final está errado e volta. A suspensão acontece na data da régua, a falha fica na trilha e aparece na tela de Inadimplência para o vendedor cobrar pelo canal dele — um e-mail errado não vira imunidade permanente.

> **Fechado:** Como proposto: transição 1/2 detectada, registrada e avisada pelo job; aviso prévio tentado em dia útil com registro; efeito não adia por falha de e-mail.

## 3. Requisitos por tarefa

Cada requisito amarra a tarefa do cronograma e o critério de aceite da issue, citado como está. “Aceite” é o que precisa ser verdade em tela ou em teste. A antecedência é escolha do vendedor entre 10 e 5 dias (F2); marcos de aviso são fixos do job (F1/F3). Nenhum dos dois é constante espalhada pelo código.

### 3.1 — Gerar automaticamente o título do próximo período (issue #290)

**Critério da issue:** “Job agendado gera 1 título por contrato no momento certo; rodar o job duas vezes não duplica título.”

- Job diário (padrão Hangfire/`IScheduledJob`) varre todos os contratos ativos do módulo financeiro (F1 — sem interruptor do vendedor), em lotes, na data de America/Sao_Paulo (E7).
- Gera o título do próximo período quando faltam ≤ antecedência escolhida no contrato (10 ou 5 dias, F2) para o vencimento, com valor fotografado pelas regras da Fase 1 (quantidade vigente, redução pendente aplicada, desconto) e trilha com origem automática.
- Idempotente por construção: unicidade (contrato, período) + verificação antes de gerar; segunda execução no mesmo dia, ou job atrasado que roda dois dias de uma vez, não duplica nem pula período.
- Nunca gera compra única, contrato cancelado/encerrado nem período já existente (F2). Título gerado à mão pelo botão (D3) é respeitado como está.
- Falha em um contrato não derruba o lote: erro fica registrado e os demais contratos geram; o próximo dia tenta de novo o que faltou.

### 3.2 — Automatizar os estágios 1 e 2 (issue #291)

**Critério da issue:** “Estágio muda sozinho até a tolerância; a partir do restrito, continua exigindo confirmação (tarefa 2.6).”

- Transição calculada para vencido (1) e tolerância (2) é detectada pelo job, gravada na trilha com origem automática e dispara o aviso do marco (3.3) — sem clique, sem confirmação (F7).
- Estágios 3, 4 e 5 seguem exatamente a E2: modo manual aguarda confirmação, modo automático aplica 3/4, cancelamento sempre confirma. A 3.2 não muda efeito nenhum de validação.
- Vale para todo contrato do módulo (F1): não há contrato “com automação desligada”.

### 3.3 — Enviar avisos automáticos nos marcos (issue #292)

**Critério da issue:** “Cada aviso enviado fica na trilha com data e canal; nenhum estágio restritivo entra em vigor sem aviso prévio em dia útil.”

- Marcos fixos do job (F1/F3): 5 dias antes do vencimento, no vencimento, vencido/tolerância e antes da suspensão — não ligáveis/desligáveis pelo vendedor.
- Todo aviso traz valor (atualizado com encargos quando vencido, composição da E3), vencimento, **data exata do próximo estágio** e a fatura em PDF anexada (F4). Texto em pt-BR, sem promessa que a régua não cumpre.
- Idempotência por (título, marco): o mesmo aviso não sai duas vezes para o mesmo título, mesmo com job repetido ou atrasado. Contrato que entra no regime no meio do atraso (deploy da fase ou contrato novo já vencido): só o marco vigente sai, sem rajada retroativa.
- Trilha registra data, canal, destinatário, marco e resultado (enviado/falhou com motivo). Falha aparece na Inadimplência (F7).
- Opt-out do cliente final suprime o envio, com registro da supressão — nunca silêncio sem rastro.

### 3.4 — Gerar a fatura a partir do título (issue #293)

**Critério da issue:** “Fatura em PDF e em link, gerada junto com o título; renegociação ou cancelamento gera fatura substituta — a original nunca é editada por cima.” **Desvio fechado na F4:** sem link — só PDF.

- Fatura nasce **junto com o título** (automático ou manual), na mesma transação: numeração mês/ano/documento do vendedor/sequência contínua (F5), emissor (vendedor), cliente final, período, itens (licença/módulos, quantidade × preço unitário), desconto, vencimento e a **regra declarada de multa e juros** do contrato (F4 — o cálculo do total é na hora do pagamento, pelo banco/provedor), sem reescrever a fotografia da emissão (F6).
- Conteúdo fotografado na emissão: mudar preço, quantidade ou desconto depois não altera fatura já emitida; título novo, fatura nova.
- Renegociação gera fatura substituta do acordo (F5); cancelamento do título/contrato marca a fatura como cancelada e, havendo título substituto, fatura nova ligada à original. Original imutável, sempre consultável.
- Espaço e campos do Pix reservados **dentro do PDF** (QR, copia-e-cola, txid) para a Fase 4 entrar sem redesenhar a fatura — nesta fase, ausentes.
- Título anterior à Fase 3 ganha fatura sob demanda pela tela, uma a uma (F5).

### 3.5 — Entregar a fatura pelos canais do vendedor (issue #294)

**Critério da issue:** “Quem recebe o link vê a fatura completa sem conta no LicenseManager; status da fatura acompanha o título (emitida, enviada, paga, vencida, renegociada, cancelada).” **Desvio fechado na F4:** a entrega é o PDF anexado/baixado, sem link; “sem conta” continua atendido.

- Nenhum link público e nenhum endpoint público novo (F4): a fatura completa vai no PDF anexado ao e-mail de aviso, sem login e sem expor nenhum outro dado do vendedor ou de outro cliente final.
- Entrega automática por e-mail com PDF anexado nos avisos (F3) e envio manual: vendedor **baixa o PDF** pela tela e envia pelos canais dele (ex.: WhatsApp), ou reenvia por e-mail pela tela, com registro na trilha.
- Status da fatura é **derivado do título**, nunca digitado: emitida → enviada (primeiro envio registrado) → paga/vencida/renegociada/cancelada conforme o título. Baixa parcial mostra saldo restante, sem fingir quitação.
- PDF baixado é a fotografia da emissão com a regra de encargos declarada (F4/F6); fatura renegociada/cancelada baixada depois mostra esse status e aponta a substituta, nunca um valor errado como se fosse devido.

### 3.6 — Registrar a referência do documento fiscal (issue #295)

**Critério da issue:** “Campo de referência (NF-e/NFS-e/recibo) salvo e exibido; a fatura deixa claro que é documento de cobrança, não nota fiscal — a emissão fiscal continua no sistema do vendedor.”

- Campo de referência fiscal na fatura (tipo + número/chave, texto livre validado por tamanho), editável pelo vendedor com trilha de quem/quando — é o único campo da fatura que muda depois da emissão, justamente porque o documento fiscal pode nascer depois da cobrança.
- Exibida na tela do vendedor e no PDF, junto do aviso fixo: “Documento de cobrança — não é nota fiscal.”
- Sem referência, nada é inventado: o campo fica vazio e a fatura continua válida como cobrança.

## 4. Desenho

### 4.1 Jobs: geração, transições e avisos

Um job diário de cobrança (ou três jobs no mesmo padrão `IScheduledJob`, decisão de implementação) roda de madrugada em America/Sao_Paulo: (1) gera títulos cuja antecedência venceu (3.1) e as faturas deles (3.4); (2) detecta transições para estágios 1/2 e marcos de aviso vencidos (3.2/3.3); (3) envia os avisos devidos. Varredura em lotes por vendedor/contrato, sem transação gigante: cada contrato é uma unidade — falha isolada não bloqueia os outros e a idempotência permite rodar de novo. Roda para todo contrato do módulo financeiro (F1 — sem interruptor do vendedor); vendedor com o módulo desligado na conta não entra, como em todo o módulo.

### 4.2 Fatura: fotografia, status derivado e substituta

A fatura guarda a fotografia da emissão (emissor, cliente final, itens, valores, vencimento) e o vínculo com o título; status e encargos exibidos são calculados na leitura a partir do título e da régua — mesma filosofia da E1, nenhuma segunda verdade gravada. Substituta é fatura nova com `fatura_origem_id`; a cadeia original → substituta é navegável na tela do vendedor.

### 4.3 Migração aditiva proposta (V020)

- Tabela `fatura`: vendedor, título, sequência contínua e número formatado mês/ano/documento/sequência (F5), fotografia (itens/valores em colunas ou JSON fotografado), `fatura_origem_id`, referência fiscal, emissão. Unicidades: (vendedor, sequência) e uma fatura vigente por título. Sem token de link (F4).
- Tabela `aviso_cobranca`: título, marco, canal, destinatário, resultado/motivo, enviado em. Unicidade (título, marco, canal) para idempotência.
- Antecedência da geração no contrato: **10 ou 5 dias** (F2), com 10 como padrão dos contratos novos e dos existentes. Nenhuma configuração de automação liga/desliga (F1) nem de marcos (F3).
- Opt-out e e-mail de cobrança no cliente final (reaproveitando `cliente_final.email`).
- Aditiva, com rollback documentado, sem tocar licença, contrato, título ou baixa existentes. Numeração V020 é proposta — confirmar a próxima livre na implementação (V019 foi a última da Fase 2).

### 4.4 Endpoints e telas

- Vendedor (papéis D7, módulo desligado = 404 sem vazar): listar/detalhar faturas, baixar o PDF, emitir fatura de título antigo, reenviar por e-mail com PDF anexado, registrar referência fiscal, escolher a antecedência (10/5) no contrato, corrigir e-mail/opt-out do cliente final.
- Público: **nenhum endpoint novo** (F4 — sem link público).
- Telas: Financeiro ganha **Faturas** (lista com status derivado, filtro e download do PDF); o contrato ganha a escolha de antecedência (10/5 dias); Inadimplência mostra falha de aviso; detalhe do título mostra a fatura e a cadeia de substitutas.

### 4.5 Trilha de auditoria

Eventos novos na trilha existente, sempre com origem (automática/manual): título gerado automaticamente, fatura emitida/substituta, aviso enviado/falho/suprimido, transição de estágio 1/2, PDF baixado/re-enviado, referência fiscal registrada, antecedência alterada. Sem trilha, a tarefa não está pronta (regra do cronograma).

## 5. Testes

Bateria T3.x com PostgreSQL real nos caminhos de produção, asserções tipadas, nenhum Skip nos testes-chave, datas determinísticas — mesmo padrão das Fases 1 e 2. E-mail em teste é capturado por dublê do `IEmailService`, nunca enviado de verdade.
| Teste | Cobre |
| --- | --- |
| **T3.1.1** | Job gera o título do próximo período na antecedência configurada, com valor fotografado e fatura junto; rodar duas vezes não duplica título nem fatura (issue #290). |
| **T3.1.2** | Job não gera compra única, contrato cancelado/encerrado, período já gerado à mão; inadimplente gera mesmo assim; redução pendente aplicada. |
| **T3.2.1** | Transição para 1 e 2 registrada e avisada sem confirmação; 3 a 5 seguem a E2 intactos (manual aguarda, automático aplica 3/4, cancelamento confirma). |
| **T3.3.1** | Avisos nos marcos com valor, vencimento e data exata do próximo estágio; mesmo marco não repete; entrar no regime no meio do atraso não gera rajada retroativa. |
| **T3.3.2** | Falha de envio e opt-out registrados na trilha e visíveis na Inadimplência; aviso de estágio restritivo tentado em dia útil antes do efeito (F7). |
| **T3.4.1** | Fatura com numeração mês/ano/documento/sequência contínua (F5), fotografia imutável com regra de encargos declarada (F4); renegociação/cancelamento gera substituta ligada, original intacta. |
| **T3.5.1** | PDF anexado ao aviso e baixável pelo vendedor, gerado sob demanda sem arquivo guardado (F6); nenhum endpoint público de fatura; status derivado acompanha o título em todos os estados, inclusive baixa parcial. |
| **T3.6.1** | Referência fiscal salva, exibida em tela e no PDF com o aviso “não é nota fiscal”; sem referência, campo vazio. |
| **T3.7.1** | **Marco de saída:** ciclo completo sem toque manual em teste — contrato mensal gera título e fatura sozinho, avisos saem nos marcos, baixa manual quita e o ciclo seguinte repete; vendedor só confirma estágio duro. |

Módulo desligado e isolamento entre vendedores provados em cada endpoint novo; antecedência fora de {5, 10} recusada; o manual (botão de gerar título, baixa) continua funcionando igual às Fases 1 e 2.

## 6. Ambiguidades e conflitos para Carlos ver

- **A1 — 3.2 × E1 (resolvida na F7):** estágio 1/2 já muda sozinho desde a Fase 2 (cálculo na leitura); a 3.2 entrega detecção, trilha e aviso da transição.
- **A2 — Aviso prévio × falha de e-mail (resolvida na F7):** obrigação de tentar em dia útil + registrar, sem adiar o efeito; a leitura literal da issue #292 (adiar até avisar) foi descartada por criar imunidade via e-mail errado.
- **A3 — Remetente da plataforma:** sem SMTP por vendedor nesta fase, aviso e fatura saem com a identidade da plataforma (F3). Entregabilidade e reconhecimento pelo cliente final são risco assumido até haver demanda real.
- **A4 — Fatura de título manual antigo:** emissão sob demanda uma a uma (F5), sem retroativo em massa.
- **A5 — Texto dos avisos:** modelos fixos em pt-BR nesta fase, com os dados do contrato; personalização de texto pelo vendedor fica fora (evolução futura).
- **A6 — Numeração da migração:** V020 é proposta; confirmar a próxima livre na implementação.
- **A7 — Documento do vendedor na numeração (F5):** o formato usa o documento cadastrado do vendedor — CNPJ, ou CPF se ele for pessoa física (Carlos, por exemplo, não tem empresa). Se o documento mudar depois, faturas já emitidas mantêm o número fotografado; só as novas usam o documento novo.
- **A8 — Desvio das issues #293/#294 (F4):** as issues pediam fatura “em PDF e em link” e entrega por link; Carlos fechou só PDF, sem link público. O desvio está registrado aqui e na F4; as issues não foram editadas.

## 7. Riscos da fase

- **Aviso errado em massa:** bug de marco ou de destinatário atinge cliente final sem revisão humana. Mitigação: idempotência por (título, marco), trilha completa e marcos fixos testados — sem interruptor do vendedor (F1), a correção é da plataforma, por deploy.
- **Entregabilidade:** SMTP único da plataforma enviando cobrança em nome de vários vendedores pode cair em spam ou queimar a reputação do domínio. Mitigação: nome/responder-para do vendedor, volume baixo no início (sem cliente real), falha visível na tela.
- **PDF encaminhado:** quem recebe o PDF pode repassar o arquivo. Mitigação: é o comportamento normal de uma fatura (F4) — o documento declara valor e regra de encargos, sem dar acesso a nenhum outro dado.
- **Memória da VM (951 MB):** job varrendo carteira e geração de PDF são os dois pontos de pressão. Mitigação: lotes, PDF sob demanda um por vez, biblioteca leve (F6).
- **Job atrasado/fora do ar:** deploy ou queda pode pular o dia do marco. Mitigação: idempotência e “marco vigente” — ao voltar, gera o que falta e avisa o marco atual, sem rajada retroativa nem período pulado.

## 8. Marco de saída da Fase 3

> **Marco de saída (cronograma):** Um contrato roda um ciclo completo sem toque manual — título gerado, fatura emitida e avisos enviados — e o vendedor só intervém para confirmar estágios duros e renegociar. Provado pelo T3.7.1 em teste, com idempotência (job duas vezes = mesmo resultado) e trilha completa do ciclo.

- ☑ Decisões F1 a F7 fechadas por Carlos em 14/12/2026 e registradas nesta spec
- ☐ Requisitos 3.1 a 3.6 contra as issues #290 a #295, um PR por tarefa (ou grupo), merge de Carlos
- ☐ Desenho entregue: jobs automáticos idempotentes, fatura em PDF fotografada com substituta e numeração mês/ano/documento/sequência, avisos com PDF anexado e trilha, papéis D7
- ☐ Bateria T3.x verde nos dois runs de CI, integração executando, nenhum Skip nos testes-chave
- ☐ Fatura preparada para o Pix da Fase 4 sem redesenho (campos/espaço reservados)

## 9. Próximos passos

1. Decisões **F1 a F7 fechadas por Carlos em 14/12/2026**, uma por vez, com as correções da F1 (jobs da plataforma) e da F4 (só PDF, sem link).
2. Spec atualizada com as decisões fechadas e subida para `docs/` do repositório (PR só de documentação).
3. Implementação tarefa a tarefa (3.1 a 3.6), um PR por tarefa com `Close #número`, CI verde nos dois runs e merge de Carlos — ritmo das fases anteriores.
