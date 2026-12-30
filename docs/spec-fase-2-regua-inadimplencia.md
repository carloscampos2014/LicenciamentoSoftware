# Spec da Fase 2 — Régua de Inadimplência

> **Supersessão registrada em 30/12/2026:** o controle pela flag
> `cliente.modulo_financeiro_ativo` foi removido por decisão de
> Carlos — o financeiro é sempre disponível para toda conta, sem
> liga/desliga. A coluna permanece no banco, sem uso no código.
> As afirmações desta spec sobre flag desligada, módulo inativo e
> D7 como controle de acesso valem só como histórico.


**LicenseManager · Módulo Financeiro de Licenças · Spec-Driven Development**

O atraso passa a ter consequência calculada, progressiva e reversível: estágios 0 a 5, encargos abertos, efeito na validação e confirmação do vendedor nos estágios duros. Os estágios duros pedem confirmação do vendedor por padrão, sem mudar o comportamento automático que já está no ar desde a Fase 0 para quem já usa — decisão E2, fechada em 12/12/2026.

| Base | Cronograma | Status |
| --- | --- | --- |
| Planejamento (PR #267), spec da Fase 0 (PR #309) e spec da Fase 1 (PR #311, Fase 1 concluída em 12/12/2026) | Fase 2, tarefas 2.1 a 2.7 — issues #283 a #289 | 7 de 7 decisões fechadas em 12/12/2026 — pronta para implementação |

> **Correção registrada em 13/12/2026 (tarefa 2.6):** conta nova nasce
> com o módulo financeiro **habilitado por padrão** — a flag
> `cliente.modulo_financeiro_ativo` passa a ter DEFAULT ligado na
> migração V018, substituindo o "desligado por padrão" da tarefa
> 0.7/D7 só para contas novas. Contas existentes mantêm o estado
> atual da flag (nenhuma linha é alterada) e a administração da
> plataforma continua podendo desligar por vendedor.

## 1. Contexto e objetivo

A Fase 1 está concluída e em produção (PRs #312 a #318, mergeadas por Carlos, deploys saudáveis): contrato sobre licença existente, título com valor fotografado, baixa manual e estorno com vigência derivada, ampliação/redução de quantidade, resumo do vendedor — tudo atrás da flag por vendedor e provado pela matriz 6 periodicidades × 2 contagens. A `configuracao_regua` já existe desde a V012, versionada por contrato/vendedor/global e semeada com os prazos da decisão 0.1. E o encanamento da suspensão já funciona desde a tarefa 0.7: flag ligada e título vencido além de `dias_ate_suspensao`, a validação devolve licença suspensa (HTTP 422) — comportamento que Carlos confirmou manter durante a Fase 1.

**Objetivo da Fase 2:** o atraso vira régua completa. O estágio da licença (0 a vencer, 1 vencido, 2 tolerância, 3 restrito, 4 suspenso, 5 cancelado) é **sempre calculado** a partir dos títulos e dos prazos do contrato, os encargos aparecem abertos em toda tela de cobrança, a validação devolve estágio, vencimento, quantidade e prazo X, e os estágios duros (3, 4 e 5) entram conforme o modo escolhido pelo vendedor no contrato — sugestão pré-selecionada: **confirmação manual**, com motivo na trilha (E2). Renegociar devolve a licença ao estágio normal na hora do registro. Ao final, em teste, uma licença atrasada percorre os estágios 0 a 5 nos prazos da sua periodicidade, a compra única quitada nunca entra na régua e qualquer baixa reverte o estágio imediatamente (marco de saída do cronograma).

**Modelo de cobrança: pré-pago (modelo Netflix)**, como registrado na Fase 0. É por isso que a régua existe: quem não paga até o vencimento entra no novo período sem ter pago, e o aperto é progressivo — nunca desligar de uma vez por três dias de atraso, nunca deixar virar cortesia permanente.

### Fora de escopo desta fase

- **Automação e avisos:** geração automática do título seguinte, avisos nos marcos da régua e fatura em PDF/link são a Fase 3. Na Fase 2 ninguém é avisado pelo sistema — o vendedor enxerga a inadimplência nas telas e cobra pelos canais dele.
- **Pix e conciliação:** cobrança Pix, webhook e baixa automática são a Fase 4. Baixa continua manual; encargos são calculados e exibidos, não cobrados por provedor.
- **Automação plena da régua:** aplicar estágios sem clique como padrão é a Fase 5, depois de a régua provar que funciona. Nesta fase o modo é escolha do vendedor no contrato, com confirmação manual como sugestão (E2) — quem já tem a suspensão automática desde a Fase 0 mantém o comportamento até trocar.
- **Portal do cliente final:** implementação futura, fora do módulo agora. O cliente final sente a régua apenas pela validação dentro do software que comprou e pelos avisos do vendedor.
- **Emissão fiscal e indicadores de carteira:** nota fiscal continua fora da plataforma (fatura não é nota fiscal); previsão detalhada e taxa de recuperação são a Fase 5.

> **Como ler esta spec:** as decisões 0.1 a 0.4 continuam sendo **escolhas do vendedor** no cadastro/contrato dele, com os valores aprovados por Carlos pré-selecionados como sugestão. As decisões **E1 a E7** da seção 2 foram **fechadas por Carlos em 12/12/2026**, uma por vez, todas como propostas: cada uma registra a classe (decisão da plataforma ou escolha do vendedor com sugestão pré-selecionada), o ator, as opções consideradas e **um exemplo com data e valor**. Em toda regra, o ator está nomeado: **a plataforma devolve status, prazo e mensagem; o software do vendedor executa** bloqueio de login, somente leitura e assento de admin. A plataforma não tem cadastro nem papel de usuário do software do cliente.

> **Contexto que não mudou:** o LicenseManager é projeto pessoal, gratuito para quem usa, **não lançado, sem cliente real vendendo e sem público-alvo escolhido**. Os valores desta spec (prazos, multa, juros, cancelamento) são sugestões de mercado pré-selecionadas para o vendedor ajustar — não foram validados com nenhum cliente real.

## 2. Decisões da Fase 2 — fechadas (E1 a E7)

Sete decisões que mudam cálculo, tela ou teste, fechadas por Carlos **uma por vez** em 12/12/2026, com exemplo concreto — mesmo portão das Fases 0 e 1, e todas fechadas como propostas. A numeração continua a série das fases anteriores com nova letra: D foi a Fase 1, **E é a Fase 2**.

| ID | Decisão | Classe | Decisão fechada em 12/12/2026 |
| --- | --- | --- | --- |
| **E1** | Estágio calculado na leitura ou materializado por job diário? | Plataforma | Calculado na leitura; gravado só o estágio *aplicado* confirmado |
| **E2** | Confirmação do vendedor nos estágios 3/4/5 — e a suspensão que já é automática desde a 0.7? | Escolha do vendedor, sugestão pré-selecionada | Vendedor escolhe no contrato; sugestão manual com confirmação; existentes mantêm o automático; cancelamento sempre confirma |
| **E3** | Encargos: multa/juros ligados por padrão? Sobre qual base? Baixa parcial abate em que ordem? | Escolha do vendedor, sugestão pré-selecionada | Ligados, 2% + 1% a.m. sobre o saldo; parcial abate juros → multa → principal |
| **E4** | Renegociação: encargos entram ou são perdoados? Vigência anda quando? | Escolha do vendedor, sugestão pré-selecionada | Encargos incorporados; estágio normal na hora, vigência só na quitação |
| **E5** | Cancelamento (estágio 5): prazo, devolução proporcional e estado final? | Escolha do vendedor, sugestão pré-selecionada | 90 dias, devolução registrada como crédito a acertar, sem reativação simples |
| **E6** | Formato da resposta de validação com estágio: campos e código HTTP? | Plataforma | Campos aditivos; 422 só no suspenso/cancelado, 200 com aviso nos demais |
| **E7** | Virada do estágio: fuso, horário e fim de semana/feriado? | Plataforma + escolha do vendedor | Data em America/Sao_Paulo; adiamento de fim de semana é opção do vendedor, sugestão desligada |

### E1 — Estágio calculado na leitura ou gravado por job?

**Classe: decisão da plataforma.** O critério da tarefa 2.1 manda o estágio ser “sempre calculado, nunca digitado” e mudar o prazo no contrato recalcula sem editar a licença. Restam dois desenhos: **(A) calcular na leitura** — toda tela e validação computa o estágio dos títulos abertos e da `configuracao_regua` vigente na hora; **(B) job diário** que varre contratos e grava o estágio do dia. O job cria uma segunda verdade que envelhece: baixa às 10h só reverteria no job da meia-noite, contra o marco de saída (“qualquer baixa reverte imediatamente”). Mas a confirmação da tarefa 2.6 precisa de algo gravado: o estágio *aplicado*, quem confirmou, quando e por quê.

**Exemplo:** título mensal de R$ 270,00 vencido em 10/12/2026, suspensão aos 15 dias. Em 25/12 o estágio calculado é 4. Se o vendedor confirma às 9h e o cliente paga às 10h, na leitura seguinte o estágio calculado volta a 0 e o aplicado confirmado é encerrado pela baixa — sem esperar job nenhum. No desenho B puro, a validação das 10h05 ainda devolveria suspensa até o job rodar.

> **Decisão fechada em 12/12/2026:**  
> **Fechado — A, com registro do aplicado:** estágio calculado na leitura é a verdade; o banco guarda apenas o estágio duro confirmado (3/4/5) com autor, data e motivo, e a trilha de cada confirmação/reversão. Job diário fica para a Fase 3 (avisos) e Fase 5 (automação), quando houver o que disparar.

### E2 — Confirmação nos estágios duros × suspensão já automática

**Classe: escolha do vendedor, com sugestão pré-selecionada.** Aqui há um conflito real entre o cronograma e o que está em produção. A tarefa 2.6 manda: “nenhum estágio duro entra sem clique do vendedor nesta fase”. Mas desde a tarefa 0.7, com a flag ligada, a suspensão **já entra sozinha** quando o atraso passa de `dias_ate_suspensao` — e Carlos confirmou manter isso na Fase 1. Três leituras: **(A)** a confirmação passa a *travar* o efeito — estágio calculado 4 sem confirmação devolve “restrita” na validação, e a suspensão automática de hoje deixa de existir; **(B)** a confirmação é só registro de ciência e o efeito continua automático (a tarefa 2.6 vira carimbo); **(C)** é escolha do vendedor no contrato — manual com confirmação ou automática — com a sugestão pré-selecionada valendo para contratos novos, e a automação plena dos estágios 3/4 chegando na Fase 5, como o cronograma já prevê.

**Exemplo:** mensal, suspensão aos 15 dias, título vencido em 10/12/2026. Em 25/12 o estágio calculado é 4. Na leitura A, se o vendedor está de férias e não clica, o cliente segue usando restrito até alguém confirmar — a régua perde o dente. Na B, suspende em 25/12 sem clique, e o “confirmar” da tela não muda nada. Na C com sugestão manual, suspende só após o clique; o vendedor que preferir pode ligar o automático no contrato dele e volta ao comportamento de hoje.

> **Decisão fechada em 12/12/2026:**  
> **Fechado — C, sugestão manual:** campo no contrato (“aplicação dos estágios duros: manual com confirmação / automática”), pré-selecionado **manual** para contratos novos na Fase 2. Contrato existente com a flag ligada mantém o comportamento atual até o vendedor trocar — nenhuma licença muda de comportamento por deploy. Estágio 5 (cancelamento) pede confirmação sempre, mesmo no automático, porque é irreversível sem novo contrato.

### E3 — Encargos: padrão, base de cálculo e ordem da baixa parcial

**Classe: escolha do vendedor, com sugestão pré-selecionada.** O planejamento sugere o padrão de mercado brasileiro: multa de 2% e juros de 1% ao mês pro rata por dia. Faltam três definições: encargos nascem **ligados** no contrato ou o vendedor liga se quiser? A base é o **valor do título** ou o **saldo** depois de baixas parciais? E quando entra uma baixa parcial, ela abate primeiro **juros e multa** (ordem usual de cobrança) ou **principal** (mais simples, mas os encargos continuam crescendo sobre saldo maior)?

**Exemplo:** título de R$ 270,00 vencido em 10/12/2026, consultado em 30/12 (20 dias de atraso). Multa 2% = R$ 5,40. Juros 1% a.m. pro rata = R$ 270,00 × 1% × 20/30 = R$ 1,80. Total devido: **R$ 277,20**, composição aberta na tela. Se o cliente paga R$ 100,00 em 30/12: abatendo juros → multa → principal, sobram R$ 177,20 de principal e os juros futuros incidem sobre isso; abatendo principal primeiro, sobram R$ 170,00 de principal mais R$ 7,20 de encargos parados — diferença pequena aqui, maior em atraso longo.

> **Decisão fechada em 12/12/2026:**  
> **Fechado:** encargos **ligados como sugestão** no contrato, multa 2% e juros 1% ao mês pré-selecionados e editáveis (inclusive zerar). Base é o **saldo em aberto** do título, recalculado no dia da consulta. Baixa parcial abate **juros, depois multa, depois principal**, e a tela mostra a composição antes e depois. Encargo nunca vira título novo sozinho: ele é calculado e exibido; só entra em valor gravado via renegociação (E4) ou baixa que o quite.

### E4 — Renegociação: encargos, formas e efeito na vigência

**Classe: escolha do vendedor, com sugestão pré-selecionada** (as formas são da plataforma; os termos de cada acordo são do vendedor). A tarefa 2.7 fixa três formas — novo vencimento, parcelamento do atrasado, junção com o período seguinte — e o efeito imediato: registrar devolve a licença ao estágio normal na hora, sem esperar a primeira parcela. O que falta: os encargos acumulados **entram** no valor renegociado ou podem ser **perdoados** como gesto comercial? E a **vigência**: renegociar estende a licença ou ela só anda quando o título renegociado for quitado, como qualquer título?

**Exemplo:** título de R$ 270,00 vencido em 10/12/2026, renegociado em 30/12 com encargos de R$ 7,20 (E3). Incorporando: novo acordo de R$ 277,20 em 2 parcelas de R$ 138,60 vencendo 10/01 e 10/02/2027; o título original fica “renegociado” e o estágio volta a 0 em 30/12. Perdoando: acordo de R$ 270,00 e os R$ 7,20 somem do devido — registrado na trilha como perdão, não como baixa. Nos dois casos, a vigência da licença só estende quando as parcelas quitarem o período, igual a título comum.

> **Decisão fechada em 12/12/2026:**  
> **Fechado:** renegociação gera título(s) novo(s) ligados ao original, que fica com status **renegociado** gravado — nunca apagado, nunca baixado. Encargos **incorporados por padrão**, com opção de perdoar parcial ou total no ato, registrada na trilha com motivo. Estágio normal imediato ao registrar; **vigência só anda na quitação** do(s) título(s) do acordo, pela política pós-quitação do contrato. Renegociar título já renegociado é permitido (novo acordo sobre o acordo), sempre com a cadeia visível.

### E5 — Cancelamento (estágio 5): prazo, devolução e estado final

**Classe: escolha do vendedor, com sugestão pré-selecionada.** O planejamento sugere cancelamento aos 90 dias do vencimento mais antigo em aberto, para qualquer periodicidade. A decisão 0.4 já fechou, como escolha do vendedor, a **devolução proporcional** ao período não usado no cancelamento por inadimplência — falta o mecanismo: a plataforma **calcula e registra** o valor a devolver (quem paga é o vendedor, fora da plataforma, como o Pix é na conta dele), ou só encerra e o acerto fica fora do sistema? E o estado final: contrato encerrado, licença sem reativação por pagamento simples (cliente que volta ganha licença nova, pela D1) e dívida **continuando registrada e cobrável** nos títulos abertos.

**Exemplo:** compra única de R$ 1.620,00 em 6 parcelas de R$ 270,00, duas pagas (R$ 540,00), terceira vencida em 10/12/2026 e nada pago depois. Aos 90 dias (10/03/2027), o vendedor confirma o cancelamento: licença provisória encerrada, títulos abertos continuam devidos na tela, e a devolução proporcional registrada é calculada sobre o tempo de uso declarado no contrato — valor exibido para o vendedor acertar, sem a plataforma mover dinheiro.

> **Decisão fechada em 12/12/2026:**  
> **Fechado:** prazo de cancelamento como campo da régua do contrato, sugestão **90 dias** do vencimento mais antigo em aberto. Confirmação do vendedor **sempre** exigida (mesmo no modo automático da E2), com motivo. A plataforma **calcula e registra** a devolução proporcional da 0.4 como valor a acertar na trilha e no detalhe do contrato; pagamento da devolução é fora da plataforma. Cancelado não reativa por baixa: baixa em título de contrato cancelado é recusada com explicação, e a dívida segue visível e cobrável.

### E6 — Resposta da validação com estágio: campos e HTTP

**Classe: decisão da plataforma.** Hoje a validação devolve sucesso ou, suspensa, HTTP 422 com “Licença suspensa.”. A tarefa 2.3 pede status, vencimento, quantidade contratada, prazo X e a mensagem-padrão no estágio 4. Desenho precisa fechar: quais campos novos, com que nomes, e o que muda de código HTTP — porque SDKs já consomem essa resposta e quebrar contrato é caro. Opções: **(A)** campos aditivos no corpo atual, 422 só em suspenso/cancelado, estágios 0–3 com 200 e aviso de pendência; **(B)** 422 também no restrito, forçando o software do vendedor a tratar; **(C)** endpoint novo de status, validação atual intacta.

**Exemplo:** mensal por usuário, título vencido em 10/12/2026, X = 15 dias. Em 20/12 (10 dias de atraso, restrito), a resposta A é 200 com `estagio: 3`, `statusFinanceiro: "restrita"`, `diasAtraso: 10`, `prazoXDias: 15`, `suspensaoEm: "2026-12-25"` — o software avisa e deixa entrar. Em 25/12, 422 com `estagio: 4` e `mensagem: "Licença suspensa."` — o software bloqueia o login e mostra a mensagem. Na B, o dia 20 já quebraria integrações que só tratam 200/422 como entra/não entra.

> **Decisão fechada em 12/12/2026:**  
> **Fechado — A:** campos aditivos e opcionais (`estagio`, `statusFinanceiro`, `vencimento`, `quantidadeContratada`, `prazoXDias`, `diasAtraso`, `proximoMarcoEm`, `mensagem`), presentes só quando há contrato financeiro com a flag ligada; licença sem contrato valida **exatamente como hoje**. HTTP 422 apenas em suspenso (4) e cancelado (5). Nomes em português seguindo o padrão atual da API, documentados para os 9 SDKs na mesma entrega.

### E7 — Virada do estágio: fuso, horário e fim de semana

**Classe: decisão da plataforma** (fuso e corte) **+ escolha do vendedor com sugestão** (fim de semana). Desde a 0.7 a suspensão usa o `CURRENT_DATE` do banco, com fuso e corte adiados para esta fase. Estágio é função de *data*, não de hora: falta fixar de quem é a data. E o planejamento pede cuidado extra: nenhum estágio restritivo (3, 4 ou 5) entra em vigor em dia sem chance real de pagar — feriado e fim de semana não mudam o vencimento financeiro, mas o *efeito* pode esperar o próximo dia útil, se o vendedor quiser.

**Exemplo:** suspensão calculada para sábado, 26/12/2026. Sem adiamento, a validação de sábado já devolve suspensa e o cliente só resolve segunda. Com adiamento ligado no contrato, o estágio calculado continua 4 para exibição e encargos, mas o *efeito* (422 e bloqueio) só vale a partir de segunda, 28/12 — e a tela mostra “suspensão efetiva em 28/12”.

> **Decisão fechada em 12/12/2026:**  
> **Fechado:** data da régua em **America/Sao_Paulo**, virada à meia-noite local, cálculo sempre por data (vencimento e baixa sem hora, como hoje). Adiamento de efeito em fim de semana/feriado como **escolha do vendedor, sugestão desligada** — ligado, adia só o efeito dos estágios 3/4/5 para o próximo dia útil, sem mudar estágio calculado nem encargos. Feriados nacionais em tabela de dados, sem API externa nesta fase.

## 3. Requisitos por tarefa

Cada requisito amarra a tarefa do cronograma e o critério de aceite da issue. “Aceite” é o que precisa ser verdade em tela ou em teste. Os prazos por periodicidade são os da decisão 0.1 — sugestões pré-selecionadas na `configuracao_regua` do contrato, nunca constantes no código:

| Periodicidade | Carência (dias de atraso) | Restrito (dias) | Suspensão (dias) | X por usuário |
| --- | --- | --- | --- | --- |
| Mensal | 0 a 5 | 6 a 14 | 15 | 15 |
| Trimestral | 0 a 7 | 8 a 24 | 25 | 25 |
| Quadrimestral | 0 a 10 | 11 a 34 | 35 | 35 |
| Semestral | 0 a 10 | 11 a 44 | 45 | 45 |
| Anual | 0 a 15 | 16 a 59 | 60 | 60 |

Leitura dos estágios sobre essa tabela (interpretação registrada na ambiguidade A1, seção 6): **0 a vencer** até o vencimento; **1 vencido** no 1º dia de atraso; **2 tolerância** do 2º dia até o fim da carência; **3 restrito** do fim da carência até a véspera da suspensão; **4 suspenso** a partir do dia de suspensão; **5 cancelado** a partir do prazo de cancelamento confirmado (E5). O título que manda é o **mais antigo em aberto com saldo**; baixa parcial não zera o relógio.

### 2.1 — Calcular o estágio da licença (issue #283)

- Estágio 0–5 calculado na leitura (E1) dos títulos abertos com saldo e da `configuracao_regua` vigente do contrato; mudar prazo no contrato recalcula na hora, sem editar licença.
- Compra única quitada nunca entra na régua; parcelada segue a régua gravada no contrato dela. Período de teste vencido sem baixa entra na régua pelo vencimento do primeiro título.
- Flag desligada ou licença sem contrato: nenhum estágio financeiro — comportamento atual intacto.

**Aceite (issue):** estágio sempre calculado, nunca digitado; mudar o prazo recalcula sem editar a licença à mão. **Testes:** T2.1.1 a T2.1.3.

### 2.2 — Calcular encargos do atraso (issue #284)

- Multa e juros conforme E3, recalculados no dia da consulta, composição aberta (principal/saldo, multa, juros, total) em toda tela que mostra título vencido: lista, detalhe, inadimplência e renegociação.
- Encargo de título a vencer é zero; de título baixado/cancelado/renegociado, congelado no valor do fechamento quando houver (renegociação incorpora ou perdoa, E4).

**Aceite (issue):** toda tela de cobrança mostra principal, multa e juros separados, recalculados no dia. **Testes:** T2.2.1 a T2.2.3.

### 2.3 — Status na validação (issue #285)

- Resposta de validação ganha os campos da E6 (fechada) quando há contrato financeiro com flag ligada: estágio, status, vencimento, quantidade contratada, prazo X, dias de atraso, próximo marco e, no estágio 4, a mensagem-padrão de licença suspensa.
- Licença sem contrato financeiro valida exatamente como hoje — mesmo corpo, mesmo HTTP.

**Aceite (issue):** resposta traz status e prazo X do por usuário; sem contrato, valida como hoje. **Testes:** T2.3.1 a T2.3.3.

### 2.4 — Efeito por instalação (issue #286)

- Do estágio 2 (tolerância) em diante, a plataforma **recusa registrar nova instalação** da licença, com motivo financeiro explícito na resposta; instalações já registradas seguem validando nos estágios 2 e 3.
- No estágio 4 aplicado, a validação das registradas devolve suspensa (422, E6); no 5, cancelada. Baixa que quita o título que manda reverte na leitura seguinte.
- Ampliação de quantidade (D6) também é recusada a partir do estágio 2, como o planejamento sinaliza — uso já contratado não é cortado antes da suspensão.

**Aceite (issue):** instalação nova recusada em tolerância; registrada recebe suspensa no estágio 4. **Testes:** T2.4.1 e T2.4.2.

### 2.5 — Efeito por usuário na fronteira certa (issue #287)

- Estágios 1 a 3: validação devolve pendência/restrita com 200 — **login permitido**, aviso é com o software do vendedor. A partir de X dias (estágio 4 aplicado): 422 suspensa com a mensagem-padrão, para o software bloquear o login.
- Baixado o título, a validação volta a permitir na leitura seguinte. Nenhum cadastro, papel ou bloqueio de usuário é criado na plataforma — a fronteira é o status devolvido.

**Aceite (issue):** antes de X devolve pendência e permite; a partir de X devolve suspensa; baixado, volta a permitir. **Testes:** T2.5.1 e T2.5.2.

### 2.6 — Confirmação do vendedor nos estágios 3, 4 e 5 (issue #288)

- Estágio calculado 3/4/5 sem confirmação aparece como **pendente de confirmação** na tela de inadimplência, com data desde quando, valor devido com encargos e botão de confirmar com motivo obrigatório — conforme o modo do contrato (E2, fechada).
- Confirmar grava estágio aplicado, autor, data e motivo na mesma transação do evento de trilha. Reverter confirmação sem baixa é permitido com motivo (o calculado continua mandando na exibição).
- Estágio 5 sempre pede confirmação, em qualquer modo (E2/E5).

**Aceite (issue):** nenhum estágio duro entra sem clique do vendedor nesta fase (no modo manual); confirmação fica na trilha. **Testes:** T2.6.1 a T2.6.3.

### 2.7 — Registrar renegociação (issue #289)

- Três formas: novo vencimento do mesmo título (reagendar), parcelamento do atrasado e junção com o período seguinte — gerando título(s) novo(s) ligado(s) ao original, conforme E4.
- Registrar devolve a licença ao estágio normal **na hora**: o título original sai do cálculo ao virar renegociado, e o novo acordo só entra na régua se ele próprio vencer.
- Original fica marcado **renegociado**, nunca apagado nem baixado; cadeia original → acordo visível no detalhe.

**Aceite (issue):** renegociar devolve ao estágio normal no registro; original marcado renegociado, nunca apagado. **Testes:** T2.7.1 a T2.7.3.

## 4. Desenho

### 4.1 Cálculo do estágio

Função pura de domínio, sem relógio escondido: recebe os títulos abertos com saldo, a `configuracao_regua` vigente e a data de referência (E7) e devolve estágio, dias de atraso, título que manda e próximo marco (data e estágio seguinte). Mesma função alimenta tela, validação e testes — uma verdade só. Título que manda é o mais antigo em aberto com saldo maior que zero; título renegociado, baixado ou cancelado não manda. Contrato cancelado/encerrado não calcula régua: devolve o estado final.

### 4.2 Estágio aplicado e confirmação

O calculado diz onde a licença *deveria* estar; o aplicado diz o que já vale como efeito. No modo manual (E2), efeito duro só com confirmação gravada; no automático, aplicado acompanha o calculado, exceto o 5. Baixa ou renegociação que tira o atraso encerra o aplicado na mesma transação e grava a reversão na trilha. A tela sempre mostra os dois quando divergem: “calculado: suspenso desde 25/12 · aplicado: restrito (aguardando confirmação)”.

### 4.3 Encargos

Calculados na leitura sobre o saldo, com a composição aberta (E3): multa percentual uma vez sobre o saldo vencido, juros mensais pro rata por dia de atraso, arredondamento único em centavos por componente exibido. Nada de encargo gravado “congelado” em título aberto — o valor de ontem não é reutilizado hoje. Baixa parcial registra quanto abateu de juros, multa e principal, nessa ordem, para a trilha fechar a conta.

### 4.4 Migração aditiva (V015)

- `configuracao_regua` ganha `dias_ate_cancelamento` (sugestão 90), `multa_percentual` e `juros_mensal_percentual` (sugestões 2 e 1), versionados como os demais prazos.
- `contrato` ganha o modo de aplicação dos estágios duros (E2) e o adiamento de fim de semana (E7), com as sugestões fechadas em E2/E7.
- `titulo` passa a aceitar status **renegociado** e ganha `titulo_origem_id` para a cadeia da renegociação; `baixa` ganha a decomposição do abatimento (juros/multa/principal).
- Tabela ou colunas de confirmação de estágio (contrato, estágio, autor, data, motivo, `encerrado_em`) — desenho final na implementação, sempre com trilha na mesma transação.
- Rollback documentado no cabeçalho da migração: derrubar só o que a V015 criou. Nenhuma licença, vigência ou título existente muda de valor.

### 4.5 Endpoints (rota `financeiro`, convenção atual)

| Método e rota | Papel | Para quê |
| --- | --- | --- |
| `GET financeiro/inadimplencia` | Leitor | Lista contratos em estágio ≥ 1: estágio calculado/aplicado, dias, devido com encargos, próximo marco |
| `GET financeiro/contratos/{id}/regua` | Leitor | Detalhe da régua: prazos vigentes, título que manda, encargos abertos, confirmações |
| `POST financeiro/contratos/{id}/regua/confirmar-estagio` | Operador | Confirma estágio duro calculado (3/4/5) com motivo |
| `POST financeiro/contratos/{id}/regua/reverter-confirmacao` | Administrador | Reverte confirmação sem baixa, com motivo |
| `POST financeiro/titulos/{id}/renegociar` | Operador | Renegocia nas três formas da 2.7, com encargos incorporados ou perdoados |

Flag desligada: 404 sem vazar dado, como nas fases anteriores. Contrato/título de outro vendedor: 404. Validação de licença não ganha endpoint novo — ganha campos (E6).

### 4.6 Telas do vendedor

- Menu Financeiro ganha **Inadimplência** (flag-gated): lista por estágio, do mais grave ao mais leve, com cliente, dias de atraso, devido com encargos abertos, próximo marco e selo “aguardando confirmação” quando calculado ≠ aplicado.
- Detalhe do contrato ganha o bloco da régua: estágio calculado e aplicado, prazos vigentes por extenso, título que manda com composição de encargos, botões confirmar/reverter e renegociar conforme papel.
- Toda tela que mostra título vencido mostra principal, multa e juros separados (2.2) — lista de títulos, detalhe, resumo e inadimplência falam a mesma conta.
- Sem aviso automático nesta fase: a tela é o aviso. Comunicação com o cliente final continua pelos canais do vendedor até a Fase 3.

### 4.7 Trilha de auditoria

Eventos novos na mesma transação da ação: `estagio_confirmado`, `confirmacao_revertida`, `renegociacao` (com forma, encargos incorporados/perdoados e títulos gerados), `cancelamento_inadimplencia` (com devolução proporcional calculada) e `estagio_revertido_baixa` quando a baixa encerra um aplicado. Mudança de estágio *calculado* sem ação humana não grava evento — ela é derivada e reproduzível dos títulos e prazos; quem grava é a confirmação e a reversão.

### 4.8 Fronteira da validação

> **Sai da plataforma:** estágio, status financeiro, vencimento, quantidade contratada, prazo X, dias de atraso, próximo marco, mensagem-padrão de licença suspensa e a recusa de nova instalação/ampliação a partir da tolerância. **Não sai da plataforma:** cadastro de usuários, bloqueio de login executado, somente leitura, assento de admin. No por usuário, bloquear após X dias com a mensagem é comportamento esperado da integração — executado pelo software do vendedor ao ler “suspensa”. Sem essa leitura no SDK dele, o bloqueio não acontece, e isso precisa estar dito na documentação dos SDKs.

## 5. Testes

Bateria T2.x em integração com PostgreSQL real pelos caminhos de produção, datas determinísticas no passado, asserções tipadas, nenhum Skip nos testes-chave. Datas de referência injetadas no cálculo — teste não depende do relógio da máquina.

| Teste | O que prova |
| --- | --- |
| T2.1.1 | Para cada periodicidade, título vencido em cada faixa produz o estágio esperado (0 a 5) com os prazos da 0.1 |
| T2.1.2 | Mudar prazo na régua do contrato recalcula o estágio sem editar licença nem afetar outro contrato |
| T2.1.3 | Baixa parcial não zera o relógio; título mais antigo em aberto manda; compra única quitada nunca entra |
| T2.2.1 | Encargos abertos conferem: R$ 270,00, 20 dias → multa R$ 5,40, juros R$ 1,80, total R$ 277,20 |
| T2.2.2 | Baixa parcial abate juros → multa → principal e a composição fecha |
| T2.2.3 | Encargos zerados no contrato não cobram nada; a vencer não tem encargo |
| T2.3.1 | Validação com contrato traz estágio, vencimento, quantidade e X; sem contrato, corpo idêntico ao atual |
| T2.3.2 | Estágios 0–3 respondem 200 com aviso; 4 e 5 respondem 422 com mensagem |
| T2.3.3 | Flag desligada: validação e endpoints financeiros como hoje, sem vazar estágio |
| T2.4.1 | Instalação nova recusada do estágio 2; registrada valida nos estágios 2 e 3 |
| T2.4.2 | Registrada recebe suspensa no 4 aplicado; baixa reverte na leitura seguinte |
| T2.5.1 | Por usuário antes de X: pendência/restrita e login permitido; a partir de X: suspensa |
| T2.5.2 | Baixado o título, validação volta a permitir; nenhum usuário é criado na plataforma |
| T2.6.1 | Modo manual: calculado 4 sem confirmação não suspende; confirmar suspende e grava trilha com motivo |
| T2.6.2 | Modo automático: 3/4 acompanham o calculado; 5 continua pedindo confirmação |
| T2.6.3 | Reverter confirmação exige Administrador e motivo; calculado continua exibido |
| T2.7.1 | Renegociar (3 formas) devolve ao estágio normal no registro; original fica renegociado |
| T2.7.2 | Encargos incorporados e perdoados fecham a conta e ficam na trilha |
| T2.7.3 | Vigência só anda na quitação do acordo; acordo vencido reentra na régua |
| **T2.8.1** | **Marco de saída:** licença atrasada percorre 0 → 5 nos prazos da periodicidade (mensal e anual), compra única quitada fora da régua, qualquer baixa reverte imediatamente |

## 6. Ambiguidades e conflitos para Carlos ver

- **A1 — Fronteira entre estágio 1 e 2.** O planejamento chama 1 de “vencido” (1 dia de atraso) e 2 de “tolerância” (dentro da carência), mas a tabela da 0.1 só tem carência/restrito/suspensão. A leitura proposta na seção 3 (1 = primeiro dia, 2 = resto da carência) é interpretação, não decisão registrada — se Carlos preferir 1 = toda a carência inicial e 2 começando num marco próprio, a régua ganha um prazo a mais.
- **A2 — Suspensão automática × confirmação (resolvida pela E2).** Era o conflito central da fase: a 2.6 pede clique, a produção já suspende sozinha. A decisão C evita mudar comportamento de contrato existente por deploy, ao custo de dois modos para explicar e testar.
- **A3 — Baixa parcial durante a régua.** Regra registrada: não zera relógio nem estágio; só a quitação do título que manda reverte. Pagamento parcial grande pode parecer injusto ao cliente final, mas zerar o relógio com R$ 1,00 destruiria a régua.
- **A4 — Vários títulos vencidos.** O mais antigo manda no estágio; encargos somam título a título. Renegociar só o mais antigo pode deixar o segundo vencido segurando o estágio — a tela precisa mostrar isso antes de confirmar a renegociação.
- **A5 — Renegociação e vigência (resolvida pela E4).** Estágio normal imediato com vigência parada pode deixar licença “normal” mas vencida na data. A E4 fechou vigência só na quitação; a alternativa de estender até o novo vencimento do acordo anteciparia período não pago e foi descartada.
- **A6 — Cancelamento e dívida (resolvida pela E5).** Cancelar encerra o contrato, mas os títulos abertos continuam devidos e visíveis. Baixa posterior é recusada pela E5 — se o cliente pagar depois do cancelamento, o registro desse recebimento fica fora do sistema nesta fase.
- **A7 — Avisos não existem ainda.** O planejamento desenha comunicação em cada estágio, mas avisos automáticos são a Fase 3. Na Fase 2, estágio duro confirmado sem aviso prévio ao cliente final é risco comercial do vendedor — a tela de confirmação deve mostrar “último contato registrado” se houver, sem prometer envio.

## 7. Riscos da fase

- **Quebrar SDKs com a validação nova:** campos aditivos e 422 só onde já era 422 (E6) minimizam; mesmo assim, os 9 SDKs precisam ler o novo status e a documentação precisa dizer que, sem leitura no login, o por usuário não bloqueia.
- **Régua errada suspendendo cliente adimplente:** cálculo é função pura testada na matriz de prazos, com data de referência injetada; confirmação manual nos estágios duros é a rede de segurança desta fase.
- **Dois modos de aplicação (E2) confundindo o vendedor:** tela mostra calculado × aplicado sempre que divergem, com o modo do contrato por extenso.
- **Encargo virando disputa:** composição aberta em toda tela e perdão só registrado com motivo; nada de valor fechado sem explicação.

## 8. Marco de saída da Fase 2

Do cronograma: *em teste, uma licença atrasada percorre os estágios 0 a 5 nos prazos da sua periodicidade, a compra única quitada nunca entra na régua, e qualquer baixa reverte o estágio imediatamente.*

- ☑ E1–E7 fechadas e registradas nesta spec em 12/12/2026
- ☐ Requisitos 2.1–2.7 contra as issues #283–#289, PRs mergeadas por Carlos
- ☐ Desenho entregue: cálculo, confirmação, encargos, renegociação, validação, telas, papéis, flag
- ☐ Bateria T2.x verde no CI, com T2.8.1 executando a travessia 0 → 5
- ☐ SDKs lendo o novo status ou, no mínimo, documentação dos 9 atualizada com a fronteira

## 9. Próximos passos

1. **E1 a E7 fechadas por Carlos em 12/12/2026**, uma por vez, todas como propostas.
2. Spec fechada sobe para `docs/` em PR só de documentação (merge direto pela regra vigente) e entra no nav do MkDocs.
3. Implementação em PRs por grupo de tarefas, `Close #número` no corpo, CI verde com integração executando, merge de Carlos.
4. Depois da Fase 2: Fase 3, automação da cobrança e faturas — avisos nos marcos que esta fase calcula.
