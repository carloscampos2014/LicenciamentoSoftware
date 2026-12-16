# Spec da Fase 5 — Carteira, indicadores e automação total da régua

**Estado: FINAL — decisões H1 a H7 fechadas por Carlos em 16/12/2026.**
**Tarefas:** 5.1 a 5.6 (issues #303 a #308). **Base:** Fases 0 a 4 fechadas na
`master` (PRs até a #346, migrações até a V031).

## 1. Contexto e objetivo

É a última fase do cronograma do módulo financeiro do vendedor. As Fases 0 a 4
entregaram o ciclo completo: contrato e título, régua de inadimplência com
confirmação, cobrança automática com fatura em PDF, e Pix com baixa automática
e conciliação. Falta o vendedor **enxergar a carteira inteira** e a régua
**andar sozinha** nos estágios que hoje exigem confirmação.

Em uma frase: o vendedor passa a ver quanto espera receber, quanto está
vencido e há quanto tempo, quanto da inadimplência se recupera e quem renova
em breve — e os estágios 3 (restrito) e 4 (suspenso) passam a entrar
automaticamente para todos, com o estágio 5 (cancelado) sempre na mão humana.

Quem age em cada regra, para não confundir:

- **A plataforma** calcula os indicadores a partir dos dados que já existem
  (contratos, títulos, baixas, renegociações e trilha), roda o job que aplica
  os estágios 3 e 4 e registra tudo na trilha.
- **O vendedor** lê o painel, decide o cancelamento (estágio 5), escolhe o
  desconto e comunica a oferta de migração de periodicidade ao cliente dele.
- **O software do vendedor** continua executando o efeito prático do estágio
  (bloquear login, modo somente leitura, assento de administrador) a partir do
  status e do prazo que a plataforma devolve na validação da licença. Nada
  nesta fase muda esse contrato.

Fora de escopo, explicitamente: portal do cliente final (implementação
futura, não é agora), envio de campanha pela plataforma (H7), qualquer
movimentação de dinheiro pela plataforma e qualquer número digitado à mão no
painel — todo indicador nasce dos dados reais.

## 2. Decisões da Fase 5 — fechadas (H1 a H7)

### H1 — Receita prevista é projeção dos contratos; faturado é título real

O título automático nasce só 10 ou 5 dias antes do vencimento (decisão F2 da
Fase 3). Se o painel somasse só títulos já gerados, o mês que vem apareceria
quase zerado mesmo com a carteira cheia — número certo na conta, errado na
leitura.

- **Previsto** de um mês = projeção dos contratos ativos: para cada renovação
  que cai naquele mês, quantidade × preço unitário × periodicidade, nas datas
  de renovação do contrato.
- **Já faturado** de um mês = soma dos títulos reais gerados com vencimento
  naquele mês.
- São **duas colunas separadas, sem misturar**. O critério de aceite da issue
  #303 ("painel bate com a soma dos títulos gerados no mesmo período") vale
  para a coluna faturado; a coluna previsto bate com a projeção dos contratos.

Exemplo fechado: 10 contratos mensais de R$ 100. Em dezembro, janeiro ainda
não tem título nenhum. O painel mostra **previsto de janeiro: R$ 1.000** e
**já faturado em janeiro: R$ 0**.

A receita prevista é separada por periodicidade (mensal, anual e demais
periodicidades existentes) e por tipo de contagem (assentos e instalações),
como pede a issue #303.

### H2 — Estágios 3 e 4 automáticos para todos, sem interruptor

**Correção de Carlos, 16/12/2026:** os estágios 3 (restrito) e 4 (suspenso)
entram automaticamente para **todos** os vendedores, **sem flag nem
interruptor do vendedor** — o mesmo desenho da decisão F1 da Fase 3, em que a
automação é job da plataforma para todo mundo.

A issue #306 pedia o contrário ("por vendedor, atrás de flag própria;
desligada, volta a exigir confirmação"). **Essa parte da issue fica
substituída por esta decisão**: não existe flag, não existe modo "voltar a
exigir confirmação" para os estágios 3 e 4. A confirmação manual da tarefa
2.6 continua valendo onde a Fase 2 a definiu (sugestão de estágio e
cancelamento), mas deixa de ser a porta de entrada dos estágios 3 e 4.

Proteção que permanece: o estágio automático **nunca entra antes do aviso de
tolerância** da tarefa 3.3. A ordem do dia (seção 4.3) garante que pagamento
confirmado baixa antes de o estágio ser aplicado.

### H3 — Taxa de recuperação mede os vencidos do período

Dos títulos que **venceram num período**, quanto foi resolvido — baixado ou
renegociado — em até **30 dias depois de cada vencimento**.

Exemplo fechado: venceram R$ 1.000 em novembro; R$ 700 foram baixados ou
renegociados até 30 dias depois de cada vencimento. Taxa de recuperação de
novembro = **70%**.

A taxa é mostrada **por valor e por quantidade de títulos**, os dois números
visíveis, sem esconder nenhum. Não é "das baixas recentes, quantas eram de
título vencido" — essa leitura mede outra coisa e não é a desta spec.

### H4 — Carteira vencida soma o saldo que falta

Faixas de atraso: **1–15, 16–30, 31–60 e mais de 60 dias**, e também por
estágio da régua. Cada faixa lista os contratos que a compõem.

As faixas somam o **saldo** devido, não o valor de face do título: baixa
parcial reduz o vencido. Exemplo fechado: título de R$ 270 vencido há 20
dias, cliente pagou R$ 100 parcial — na faixa 16–30 entram **R$ 170**, não
R$ 270.

Assim o total das faixas é o total vencido que o Resumo da Fase 1 já mostra,
como pede o critério de aceite da issue #304.

### H5 — Estágio 5 (cancelado) nunca é automático

Contrato vencido há **90 dias** (padrão da Fase 2) entra como **sugestão** de
cancelamento. Cancelar exige **clique e motivo do vendedor**, sempre — mesmo
com os estágios 3 e 4 automáticos para todos. É a única etapa da régua que
nunca automatiza neste cronograma (issue #307).

### H6 — Renovações dos próximos 60 dias, anuais em destaque

O painel lista os contratos que renovam nos próximos **60 dias**, ordenados
por data, com os **anuais em destaque**: anual é dinheiro grande e decisão do
cliente, e o vendedor precisa de tempo para conversar antes da véspera.

Exemplo: contrato anual de R$ 3.000 que renova em 45 dias aparece destacado
hoje, não na semana do vencimento.

### H7 — Migração de periodicidade: plataforma lista e aplica, vendedor vende

Campanha de migração de periodicidade (ex.: mensal para anual com desconto) a
partir dos dados reais da carteira:

- A **plataforma** lista os contratos elegíveis e **aplica a troca** quando o
  cliente aceita. A mudança vale **só do período seguinte**; título já gerado
  nunca muda.
- O **desconto é decisão comercial do vendedor** e **quem comunica a oferta é
  ele**. A plataforma **não envia campanha** — sem e-mail de oferta, sem
  disparo dentro da plataforma.

## 3. Requisitos por tarefa

### 5.1 — Receita prevista por mês (issue #303)

- Painel com, por mês: **previsto** (projeção dos contratos, H1) e **já
  faturado** (títulos reais), em colunas separadas.
- Quebra por periodicidade e por tipo de contagem (assentos e instalações),
  nas duas colunas.
- Nenhum número digitado: previsto sai dos contratos ativos, faturado sai dos
  títulos gerados. A coluna faturado bate com a soma dos títulos do período
  (critério da issue); a coluna previsto bate com a projeção recalculada dos
  contratos.
- Horizonte de meses exibidos e regra de quem entra na projeção: ver leituras
  A1 e A2 na seção 6.

### 5.2 — Carteira vencida por faixa e por estágio (issue #304)

- Faixas 1–15, 16–30, 31–60 e mais de 60 dias de atraso, somando **saldo**
  (H4), e a mesma carteira agrupada por estágio da régua.
- Cada faixa e cada estágio **listam os contratos** que os compõem, com saldo
  e dias de atraso de cada um.
- O total das faixas é o total vencido do Resumo da Fase 1 — os dois números
  têm que ser o mesmo, calculado da mesma fonte.

### 5.3 — Taxa de recuperação e renovações (issue #305)

- Taxa de recuperação pela leitura H3: coorte dos títulos vencidos no
  período, resolvidos (baixados ou renegociados) em até 30 dias do
  vencimento, por valor e por quantidade.
- Renovações dos próximos 60 dias ordenadas por data, anuais em destaque
  (H6), a partir dos vencimentos reais dos contratos.
- A issue #305 descreve a taxa como "calculada das baixas e renegociações
  reais dos últimos 30 dias"; a leitura fechada em H3 precisa a conta: a
  coorte é a dos **vencidos** do período e a janela de 30 dias conta de cada
  vencimento. As baixas e renegociações continuam sendo as reais — muda o
  denominador, que é o que a decisão fechou.

### 5.4 — Estágios 3 e 4 automáticos para todos (issue #306)

- Job da plataforma aplica os estágios 3 (restrito) e 4 (suspenso) na data
  calculada pela régua da Fase 2, para **todos** os vendedores, **sem flag**
  (H2 — substitui a parte da issue que pedia flag própria).
- O estágio automático nunca entra antes do aviso de tolerância da 3.3, e
  nunca sobre contrato cujo pagamento já foi confirmado e baixado — a ordem
  dos jobs do dia (seção 4.3) e a conferência na hora da aplicação garantem
  isso.
- Cada aplicação automática grava trilha com o motivo (dias de atraso, título
  e saldo que a causaram), para o vendedor auditar depois. Repetir o job no
  mesmo dia não duplica efeito nem trilha.
- Pagamento que quita o atraso reverte o estágio pela leitura já existente
  (estágio calculado na leitura, decisão E1 da Fase 2); a automação não cria
  um segundo caminho de reversão.

### 5.5 — Estágio 5 sempre com confirmação humana (issue #307)

- Aos 90 dias de atraso (padrão), o contrato aparece como sugestão de
  cancelamento; cancelar exige clique e motivo do vendedor (H5).
- Nenhum job cancela contrato. O teste de saída prova isso com a automação
  dos estágios 3 e 4 ligada e um contrato além dos 90 dias: ele continua
  suspenso e sugerido, não cancelado.
- O cancelamento segue as regras já fechadas na Fase 2 (reembolso proporcional
  registrado e pago fora da plataforma, sem reativação).

### 5.6 — Campanha de migração de periodicidade (issue #308)

- Lista de contratos elegíveis gerada dos dados reais da carteira (ex.:
  mensais ativos e em dia), com os valores que a troca envolveria.
- Aplicar a troca muda a periodicidade **do período seguinte em diante**;
  título já gerado não muda, vigência corrente não muda.
- Desconto e comunicação da oferta são do vendedor (H7); a plataforma não
  envia campanha.
- Critério de elegibilidade padrão e onde o desconto é registrado: ver
  leituras A5 e A6 na seção 6.

## 4. Desenho

### 4.1 Fontes de dados — nada novo para digitar

Todos os indicadores leem o que as Fases 0 a 4 já gravam:

| Indicador | Fonte |
|---|---|
| Previsto (H1) | Contratos ativos: quantidade, preço unitário, periodicidade e datas de renovação |
| Já faturado (H1) | Títulos gerados, pelo mês de vencimento |
| Carteira vencida (H4) | Títulos vencidos com saldo aberto; saldo = valor devido menos baixas |
| Taxa de recuperação (H3) | Títulos vencidos no período × baixas e renegociações até 30 dias do vencimento |
| Renovações (H6) | Datas de renovação/vencimento reais dos contratos |
| Estágios 3/4 (H2) | Régua da Fase 2 sobre o atraso real, com trilha de cada aplicação |
| Elegíveis à migração (H7) | Contratos reais da carteira, pelo critério da leitura A5 |

Indicador é leitura calculada, não tabela nova de números: se um título é
baixado, renegociado ou cancelado, o painel do próximo acesso já reflete.
Migração de banco só se uma tarefa precisar guardar fato novo (ex.: registro
da aplicação automática de estágio, se a trilha atual não comportar) — e aí
aditiva, com rollback, como nas fases anteriores.

### 4.2 Regras de projeção da receita prevista

- Cada contrato ativo projeta uma renovação por período, no valor quantidade
  × preço unitário × periodicidade vigente do contrato, no mês da data de
  renovação.
- Contrato em período de teste declarado, suspenso ou cancelado: leitura A2
  (seção 6) — a proposta é projetar só contrato ativo e pagante; suspenso
  aparece na carteira vencida, não na receita prevista.
- Crédito de contrato (decisão A6 da Fase 4, confirmada por Carlos) abate o
  próximo título quando ele nasce; a projeção mostra o valor do período sem
  fingir que o crédito é receita nova — leitura A3.
- Troca de periodicidade aplicada (5.6) muda a projeção dos períodos
  seguintes, nunca o mês do título já gerado.

### 4.3 Ordem dos jobs do dia

Jobs existentes, todos em America/Sao_Paulo: títulos 00:30, cobranças Pix
00:40, detecção de estágios 00:45, conferência no provedor 00:50, avisos
01:00.

O job que **aplica** os estágios 3 e 4 entra **depois da conferência no
provedor (00:50) e antes dos avisos (01:00)** — proposta: **00:55**. Assim,
pagamento que o webhook perdeu já baixou na conferência e não gera suspensão
indevida, e o aviso do dia já sai contando o estágio aplicado. A aplicação
também confere, na hora, se o atraso que justificava o estágio continua
existindo; se o título foi baixado ou renegociado entre a detecção e a
aplicação, o estágio não entra.

### 4.4 O que o painel não faz

- Não edita número: corrigir indicador é corrigir o dado (baixar, renegociar,
  cancelar), nunca digitar por cima.
- Não mistura previsto com faturado numa soma só (H1).
- Não cancela contrato (H5) e não envia campanha (H7).
- Não expõe dado de um vendedor para outro: todo indicador é do vendedor
  logado, com o mesmo isolamento das telas financeiras existentes.

## 5. Testes

Bateria por tarefa, integração com PostgreSQL real e datas determinísticas,
sem teste-chave pulado:

- **T5.1.1** — 10 contratos mensais de R$ 100 sem título de janeiro: previsto
  de janeiro R$ 1.000, faturado R$ 0 (exemplo H1). Com títulos gerados, a
  coluna faturado bate com a soma dos títulos; quebras por periodicidade e
  por tipo de contagem somam o total.
- **T5.2.1** — Título de R$ 270 vencido há 20 dias com baixa parcial de
  R$ 100 entra na faixa 16–30 com R$ 170 (exemplo H4); soma das faixas igual
  ao total vencido do Resumo; cada faixa lista os contratos.
- **T5.3.1** — R$ 1.000 vencidos no período, R$ 700 resolvidos em até 30 dias
  de cada vencimento: taxa de 70% por valor, e a taxa por quantidade ao lado
  (exemplo H3). Resolução no dia 31 não conta. Renovações de 60 dias
  ordenadas por data, anual em destaque, fora da janela não aparece.
- **T5.4.1** — Contrato que cruza o limiar do estágio 3 e depois o do 4:
  estágio entra na data calculada, depois do aviso de tolerância, sem
  confirmação e sem flag; trilha gravada; rodar o job de novo não duplica.
  Pagamento confirmado antes da aplicação impede o estágio. Quitar reverte
  pela leitura.
- **T5.5.1** — Contrato além de 90 dias com automação ligada: continua
  suspenso e sugerido, **não** cancelado; cancelar exige clique e motivo, e
  sem motivo é recusado.
- **T5.6.1** — Lista de elegíveis sai dos contratos reais; aplicar a troca
  muda só o período seguinte, título já gerado intacto, projeção dos meses
  seguintes reflete a nova periodicidade.
- **T5.7.1 (saída)** — Ciclo completo de um vendedor em teste: painel
  conferido contra títulos e contratos, estágios 3 e 4 automáticos por um
  ciclo inteiro, nenhuma suspensão indevida na trilha, estágio 5 só na mão
  humana.

## 6. Ambiguidades e leituras para Carlos ver

Decisões H1 a H7 estão fechadas. As leituras abaixo são de implementação,
propostas nesta spec para serem confirmadas ou corrigidas na revisão de cada
tarefa — nenhuma delas reabre decisão fechada:

- **A1 — Horizonte do painel de receita:** proposta de mostrar o mês corrente
  e os próximos 11 meses (12 meses no total), para o anual aparecer inteiro.
- **A2 — Quem entra na projeção:** proposta de projetar só contrato ativo e
  pagante. Contrato em teste declarado, suspenso (estágio 4) ou cancelado
  fica fora do previsto; suspenso continua na carteira vencida. Contrato
  restrito (estágio 3) continua projetando, porque ainda é cliente pagante em
  atraso.
- **A3 — Crédito na projeção:** o previsto mostra o valor do período; o
  crédito que vai abater o próximo título aparece como informação separada,
  sem reduzir o previsto nem virar receita.
- **A4 — Período da taxa de recuperação:** proposta de fechar a coorte por
  mês de vencimento e só publicar a taxa do mês quando a janela de 30 dias do
  último vencimento dele já fechou; mês ainda aberto aparece como "em
  apuração", para a taxa não nascer baixa e subir depois.
- **A5 — Elegível à migração:** proposta padrão de contrato mensal ativo, em
  dia (sem título vencido) e com pelo menos um período pago; o vendedor pode
  incluir ou excluir contratos da lista antes de aplicar.
- **A6 — Onde o desconto mora:** proposta de registrar o desconto como o novo
  preço do período seguinte no próprio contrato (com trilha do valor antigo,
  do novo e do motivo "migração de periodicidade"), sem criar tabela de
  campanha.
- **A7 — Horário do job de estágios:** 00:55 America/Sao_Paulo, entre a
  conferência no provedor (00:50) e os avisos (01:00), pelo motivo da seção
  4.3.

Conflitos com as issues, registrados de propósito:

- **Issue #306 × H2:** a issue pede flag por vendedor; Carlos decidiu sem
  interruptor para todos. Vale H2.
- **Issue #303 × H1:** o critério "bate com os títulos" vale para a coluna
  faturado; o previsto é projeção de contratos. Vale H1.
- **Issue #305 × H3:** a taxa é da coorte dos vencidos do período resolvida
  em 30 dias, não das baixas dos últimos 30 dias. Vale H3.

## 7. Riscos da fase

- **Suspensão indevida** é o risco central: estágio 4 automático sobre cliente
  que já pagou. Mitigações na spec: job depois da conferência no provedor,
  conferência do atraso na hora da aplicação, aviso de tolerância sempre
  antes, trilha auditável e reversão pela leitura ao quitar.
- **Número bonito e errado:** previsto misturado com faturado, faixa somando
  valor de face ou taxa com denominador trocado fariam o painel mentir com
  cara de certo. H1, H3 e H4 fecham essas três leituras, e os testes T5.1.1 a
  T5.3.1 prendem os exemplos fechados.
- **Projeção otimista demais:** projetar contrato suspenso ou em teste infla
  a receita prevista. A leitura A2 corta isso; se Carlos preferir outra
  regra, muda a A2 antes da 5.1, não depois do painel pronto.

## 8. Marco de saída da Fase 5

Painel conferido contra os títulos e os contratos (faturado bate com títulos,
previsto bate com a projeção, faixas somam o total vencido do Resumo),
estágios 3 e 4 automáticos para todos por um ciclo completo sem suspensão
indevida na trilha, estágio 5 provado como nunca automático, e lista de
migração gerada dos dados reais com troca valendo só do período seguinte.

Com isso fecha o cronograma das Fases 0 a 5 do módulo financeiro do vendedor.
O portal do cliente final continua sendo implementação futura, fora deste
cronograma.

## 9. Próximos passos

1. Merge desta spec (documentação).
2. Tarefas 5.1 a 5.6, uma por vez, cada uma com sua issue (#303 a #308), PR
   com `Close #número`, CI verde nos dois runs com integração executando e
   merge de Carlos — o ritmo das fases anteriores.
3. Na revisão de cada tarefa, confirmar ou corrigir a leitura A
   correspondente antes de implementar.
