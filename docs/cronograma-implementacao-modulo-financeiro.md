# Cronograma de Implementação — Módulo Financeiro de Licenças

A sequência faseada para transformar o planejamento financeiro já definido — contas a receber, periodicidades, inadimplência, faturas, Pix e conciliação — em código no LicenseManager, com tarefas claras, objetivas e verificáveis em cada fase.

> **Como este cronograma funciona.** São 6 fases, da 0 à 5, executadas em ordem. Cada fase só começa quando a anterior atinge o seu marco de saída. Cada tarefa tem um número (ex.: 1.3) e um critério de aceite: o que precisa ser verdade, em tela ou em teste, para a tarefa ser considerada pronta. Não há data de calendário neste documento — as durações são esforço indicativo, porque ainda não há data de início nem cliente real vendendo pela plataforma.

## O que cada fase entrega, em uma frase

- **Fase 0 — Decisões e fundação:** as regras em aberto viram decisão registrada e a base técnica (modelo de dados, migração, flag) fica pronta.
- **Fase 1 — Núcleo financeiro:** contrato gera título, baixa manual estende a licença em exatamente um período. É o mínimo usável.
- **Fase 2 — Régua de inadimplência:** os estágios 0 a 5 passam a ser calculados e devolvidos na validação, com confirmação do vendedor nos estágios duros.
- **Fase 3 — Automação e faturas:** título seguinte, avisos e fatura em PDF e link deixam de ser manuais.
- **Fase 4 — Pix e conciliação:** a fatura ganha cobrança Pix na conta do vendedor e o pagamento confirmado baixa o título sozinho.
- **Fase 5 — Carteira e automação total:** indicadores, previsão e os estágios 3 e 4 automáticos, depois de a régua provar que funciona.

> **Fora deste cronograma:** o portal do cliente final para ver as próprias licenças e faturas. Ele é implementação futura, não entra em nenhuma fase abaixo. Neste cronograma, o cliente final recebe fatura e avisos pelos canais do vendedor e sente a licença apenas pela validação dentro do software que comprou.

*Base: Planejamento Financeiro de Licenças — Periodicidades e Inadimplência (14 páginas) e Controle Financeiro de Contas a Receber. Plataforma: LicenseManager (sistema de licenciamento, gratuito para quem usa; o financeiro planejado aqui é o do negócio do vendedor da licença).*

## Visão geral: cada fase entrega algo usável e destrava a próxima

Nenhuma fase é "preparação invisível". Ao fim de cada uma, o vendedor consegue fazer algo que não fazia antes, e é isso que autoriza a fase seguinte a começar.

| Fase | Entrega principal | Marco de saída (portão) | Depende de |
|---|---|---|---|
| **0** | Decisões registradas + modelo de dados e migração do módulo financeiro | Documento de decisões assinado por Carlos e migração aplicada em ambiente de teste sem alterar licenças atuais | Planejamento aprovado |
| **1** | Contrato, título por período e baixa manual | Um contrato de cada periodicidade gera o título certo e a baixa estende a licença em 1 período, com testes passando | Fase 0 |
| **2** | Régua de inadimplência calculada e devolvida na validação | Licença atrasada percorre os estágios 0 a 5 em teste, com reversão imediata após a baixa | Fase 1 |
| **3** | Geração automática, avisos e fatura PDF/link | Um ciclo completo roda sem geração manual: título, fatura e avisos saem sozinhos | Fase 2 |
| **4** | Pix na fatura, webhook e conciliação | Pagamento Pix de teste baixa o título, estende a licença e duplicidade de webhook não baixa duas vezes | Fase 3 + conta de teste do provedor |
| **5** | Indicadores e estágios 3 e 4 automáticos | Painel de carteira no ar e régua automática ligada por flag, com trilha completa | Fases 3 e 4 rodando |

### Regras que valem para todas as fases

- **Fluxo de entrega:** uma branch por fase, um pull request por fase (ou por grupo de tarefas da mesma fase), merge somente com aprovação de Carlos e CI verde — o mesmo fluxo já usado no projeto.
- **Nada automático sem flag:** geração, avisos, webhook e cada estágio automático nascem atrás de uma configuração liga/desliga por vendedor. Desligar a flag volta o comportamento ao manual, sem deploy.
- **Teste antes do merge:** cada tarefa que muda cálculo (valor, encargos, vigência, estágio) entra com teste automatizado cobrindo o critério de aceite dela.
- **Trilha obrigatória:** toda geração, baixa, mudança de estágio, renegociação e conciliação grava data, origem (manual ou automática) e motivo. Sem trilha, a tarefa não está pronta.
- **Licenças atuais não mudam:** nenhuma migração altera vigência, quantidade ou status de licença já existente. Contrato financeiro nasce vazio e é criado contrato a contrato.

## Linha do tempo indicativa: a ordem é fixa, o calendário não

As durações abaixo são esforço indicativo para um desenvolvedor trabalhando sozinho no projeto, na sequência indicada. Elas servem para comparar o tamanho das fases entre si — não são promessa de data. A Fase 4 é a maior porque depende de um sistema externo (o provedor de pagamento) e dos seus testes de webhook.

| Fase | Esforço indicativo | O que pode esticar o prazo |
|---|---|---|
| 0 — Decisões e fundação | 1 semana | Decisão adiada sobre X, pro-rata ou provedor Pix |
| 1 — Núcleo financeiro | 3 semanas | Ajustes no modelo de licença atual para ligar título e vigência |
| 2 — Régua de inadimplência | 2 semanas | Testes de validação nos SDKs que consomem o novo status |
| 3 — Automação e faturas | 2 semanas | Layout da fatura e canais de envio do vendedor |
| 4 — Pix e conciliação | 3 semanas | Homologação do provedor, webhook e casos de divergência |
| 5 — Carteira e automação total | 2 semanas | Período de observação da régua antes de automatizar os estágios |
| **Total indicativo** | **13 semanas** | Em sequência, sem paralelismo entre fases |

### O que pode rodar em paralelo, sem quebrar a ordem

- O layout da fatura (tarefa 3.4) pode ser desenhado durante a Fase 2, porque ele só depende do conteúdo do título, já definido na Fase 1.
- A conta de teste do provedor Pix e a leitura da documentação da API (tarefa 4.1) podem começar durante a Fase 3.
- Os testes dos SDKs com os novos status (tarefas 2.3 e 2.5) podem ser preparados junto com a tarefa 2.3, usando respostas simuladas.
- Tudo o resto é sequencial: não se automatiza (Fase 3) o que ainda não funciona manual (Fase 1), nem se automatiza a suspensão (Fase 5) antes de a régua ser observada (Fases 2 a 4).

> **Premissa honesta:** os prazos e percentuais do planejamento são padrões de mercado, ainda não validados por um vendedor real. Este cronograma, portanto, prevê a Fase 0 para registrar as decisões como configuração — nunca como valor fixo no código — de modo que corrigir um prazo depois seja trocar um parâmetro, não reescrever a régua.

## Fase 0 — Decisões e fundação técnica

**Objetivo:** nenhuma linha do módulo financeiro é escrita sobre uma regra em aberto. Ao fim desta fase, cada decisão do planejamento tem uma resposta registrada e a base de dados está pronta para receber contrato, título e baixa.

| ID | Tarefa | Entrega / critério de aceite |
|---|---|---|
| 0.1 | Fechar os prazos da régua por periodicidade: carência, período restrito e o X do por usuário (dias até bloquear o login) | Tabela de prazos preenchida para mensal, trimestral, quadrimestral, semestral e anual, partindo dos padrões do planejamento (ex.: mensal suspende com 15 dias; anual, com 60), salva como configuração padrão editável por contrato |
| 0.2 | Fechar a política pós-quitação do atraso | Decisão registrada: quitado um título atrasado, o novo período conta do fim da vigência anterior ou da data da baixa — uma das duas, escrita no contrato |
| 0.3 | Fechar quantidade no meio do ciclo: ampliação de assentos/instalações e troca de máquina | Decisão registrada por tipo: ampliação cobra pro-rata ou só no título seguinte; troca de máquina é transferência ou nova compra |
| 0.4 | Fechar compra única parcelada e primeira ativação | Decisões registradas: política de devolução no cancelamento por falta de pagamento; licença nova nasce só após a 1ª baixa ou com teste declarado, e por quantos dias |
| 0.5 | Escolher o primeiro provedor Pix | Um provedor escolhido para a Fase 4 (Asaas ou Mercado Pago, os exemplos do planejamento) e conta de teste criada; a escolha do vendedor entre provedores fica para depois da Fase 4 |
| 0.6 | Modelar e migrar as tabelas do módulo: contrato, título, baixa, evento de trilha e configuração da régua | Migração aplicada em teste; licença existente continua validando igual, sem contrato financeiro |
| 0.7 | Criar a flag do módulo financeiro por vendedor, desligada por padrão | Com a flag desligada, nenhuma tela ou validação muda; com ela ligada em teste, as telas da Fase 1 aparecem |

> **Marco de saída da Fase 0:** documento de decisões (tarefas 0.1 a 0.5) aprovado por Carlos, migração rodada em teste e flag funcionando. Sem esse marco, a Fase 1 não começa.

## Fase 1 — Núcleo financeiro: contrato, título e baixa manual

**Objetivo:** o vendedor cadastra o contrato, o sistema gera o título do período com o valor calculado — nunca digitado — e a baixa manual estende a licença em exatamente um período. É o mínimo usável do módulo.

| ID | Tarefa | Entrega / critério de aceite |
|---|---|---|
| 1.1 | Cadastrar contrato de licença: cliente final, produto/módulos, periodicidade, dia de vencimento, valor e desconto | Tela salva contrato nas 6 periodicidades; o ciclo aparece por extenso ("a cada 4 meses, 3 cobranças por ano" no quadrimestral), nunca só pelo nome |
| 1.2 | Registrar no contrato o tipo de contagem e a quantidade: por usuário (assentos) ou por instalação (máquinas), com preço unitário | Valor do período calculado como quantidade × preço unitário, com o desconto da periodicidade; campo de valor total não é editável à mão |
| 1.3 | Gerar o título do período ligado ao contrato, com situação própria (aberto, a vencer, vencido, baixado, renegociado, cancelado) | Um título por período no recorrente; um só na compra única quitada; um por parcela na compra única parcelada, que nasce como licença provisória |
| 1.4 | Dar baixa manual no título (data, valor recebido, forma de recebimento) | Baixa estende a vigência em exatamente 1 período a partir do fim da vigência atual; pagar adiantado acumula, nunca encurta; evento gravado na trilha |
| 1.5 | Aplicar ampliação e redução de quantidade conforme a decisão 0.3 | Ampliação gera a cobrança definida (pro-rata ou próximo título); redução só vale do período seguinte, sem recalcular período já pago |
| 1.6 | Montar a tela do vendedor: contratos, títulos em aberto, vencidos e previsão simples de entradas | Vendedor lista o que cada cliente final deve, com vencimento e situação, sem exportar para planilha |
| 1.7 | Cobrir o ciclo com testes automatizados | Teste para cada periodicidade: geração do título, cálculo do valor e extensão da vigência na baixa — os 6 cenários verdes no CI |

> **Marco de saída da Fase 1:** criar, em teste, um contrato de cada periodicidade e de cada tipo de contagem, gerar os títulos, baixar um deles e conferir a vigência estendida em 1 período. A partir daqui o controle já substitui a planilha, mesmo sem automação.

## Fase 2 — Régua de inadimplência e efeito na licença

**Objetivo:** o atraso passa a ter consequência calculada, progressiva e reversível. Nesta fase o sistema calcula os estágios e o vendedor confirma os efeitos duros — nada é suspenso automaticamente ainda.

| ID | Tarefa | Entrega / critério de aceite |
|---|---|---|
| 2.1 | Calcular o estágio da licença (0 a vencer, 1 vencido, 2 tolerância, 3 restrito, 4 suspenso, 5 cancelado) a partir dos títulos e dos prazos do contrato | Estágio é sempre calculado, nunca digitado; mudar o prazo no contrato recalcula o estágio sem editar a licença à mão |
| 2.2 | Calcular encargos do atraso: multa de 2% e juros de 1% ao mês, pro rata por dia, conforme o contrato | Toda tela de cobrança mostra a composição aberta: principal, multa e juros separados, recalculados no dia |
| 2.3 | Devolver o status da licença na validação, com vencimento, quantidade contratada e, no estágio 4, a mensagem-padrão de licença suspensa | Resposta de validação traz status e prazo X do por usuário; licença sem contrato financeiro valida como hoje |
| 2.4 | Aplicar o efeito por instalação: do estágio 2, recusar novas instalações; no estágio 4, validação das registradas devolve "suspensa" | Teste: instalação nova é recusada em tolerância e a registrada recebe status de suspensa no estágio 4 |
| 2.5 | Aplicar o efeito por usuário na fronteira certa: login permitido nos estágios 1 a 3 e, depois de X dias, status "suspensa" para o software do vendedor bloquear o login com a mensagem de licença suspensa | Teste: antes de X dias a validação devolve pendência e o login é permitido; a partir de X dias devolve "suspensa"; baixado o título, volta a permitir. A plataforma não cria cadastro nem papel de usuário do software do cliente |
| 2.6 | Exigir confirmação do vendedor para aplicar os estágios 3, 4 e 5, com motivo registrado | Nenhum estágio duro entra sem clique do vendedor nesta fase; a confirmação fica na trilha |
| 2.7 | Registrar renegociação: novo vencimento, parcelamento do atrasado ou junção com o período seguinte | Renegociar devolve a licença ao estágio normal na hora do registro; o título original fica marcado "renegociado", nunca apagado |

> **Marco de saída da Fase 2:** em teste, uma licença atrasada percorre os estágios 0 a 5 nos prazos da sua periodicidade, a compra única quitada nunca entra na régua, e qualquer baixa reverte o estágio imediatamente.

## Fase 3 — Automação da cobrança e faturas

**Objetivo:** o ciclo gira sozinho no caminho normal: o título seguinte nasce com antecedência, os avisos saem nos marcos da régua e cada título vira uma fatura pronta para enviar.

| ID | Tarefa | Entrega / critério de aceite |
|---|---|---|
| 3.1 | Gerar automaticamente o título do próximo período, com antecedência configurável (padrão do planejamento: 10 dias antes do vencimento) | Job agendado gera 1 título por contrato no momento certo; rodar o job duas vezes não duplica título |
| 3.2 | Automatizar os estágios 1 e 2 (vencido e tolerância), mantendo 3 a 5 com confirmação do vendedor | Estágio muda sozinho até a tolerância; a partir do restrito, continua exigindo confirmação (tarefa 2.6) |
| 3.3 | Enviar avisos automáticos nos marcos: antes do vencimento, no vencimento, na tolerância e antes da suspensão, sempre com a data exata do próximo estágio | Cada aviso enviado fica na trilha com data e canal; nenhum estágio restritivo entra em vigor sem aviso prévio em dia útil |
| 3.4 | Gerar a fatura a partir do título: numeração sequencial por vendedor, emissor, cliente final, período, itens (licença, módulos, quantidade × preço unitário), desconto, vencimento e encargos quando vencida | Fatura em PDF e em link, gerada junto com o título; renegociação ou cancelamento gera fatura substituta — a original nunca é editada por cima |
| 3.5 | Entregar a fatura pelos canais do vendedor (e-mail ou envio manual pelo link), sem exigir login do cliente final | Quem recebe o link vê a fatura completa sem conta no LicenseManager; status da fatura acompanha o título (emitida, enviada, paga, vencida, renegociada, cancelada) |
| 3.6 | Registrar na fatura a referência do documento fiscal do vendedor, quando houver | Campo de referência (NF-e/NFS-e/recibo) salvo e exibido; a fatura deixa claro que é documento de cobrança, não nota fiscal — a emissão fiscal continua no sistema do vendedor |

> **Marco de saída da Fase 3:** um contrato roda um ciclo completo sem toque manual — título gerado, fatura emitida e avisos enviados — e o vendedor só intervém para confirmar estágios duros e renegociar.

## Fase 4 — Pix e conciliação automática

**Objetivo:** fechar o ciclo sem toque manual no caminho normal: fatura emitida, Pix pago na conta do vendedor, baixa dada e licença estendida. O trabalho humano fica só nas divergências.

| ID | Tarefa | Entrega / critério de aceite |
|---|---|---|
| 4.1 | Criar a camada de integração com o provedor escolhido na tarefa 0.5, com ambientes de teste e produção separados | Cobrança de teste criada e consultada pela API do provedor a partir do LicenseManager |
| 4.2 | Guardar as credenciais de cada vendedor (chave de API e segredo do webhook) criptografadas e separadas por conta | Nenhuma credencial aparece em tela, log ou resposta de API; sem credencial ativa, a fatura sai sem Pix e a baixa volta a ser manual |
| 4.3 | Criar a cobrança Pix ao gerar a fatura, com identificador próprio (referência e txid), QR Code e código copia e cola embutidos na fatura | Fatura de teste exibe QR e copia e cola pagáveis na conta do vendedor — o dinheiro não passa pela plataforma, que não guarda dado de cartão |
| 4.4 | Receber o webhook de pagamento com validação de assinatura e idempotência | O mesmo evento enviado 2 vezes baixa o título 1 vez só; evento com assinatura inválida é rejeitado e registrado |
| 4.5 | Dar a baixa automática a partir do webhook: conferir valor, baixar o título, estender a licença e reverter o estágio da régua | Pagamento de teste confirmado aparece como baixa em segundos, com a vigência estendida em 1 período e a origem "automática" na trilha |
| 4.6 | Rodar conferência periódica com o provedor (consulta das cobranças do dia) como reserva do webhook | Pagamento feito com o webhook desligado em teste é conciliado pela conferência, sem baixa duplicada |
| 4.7 | Montar a tela de conciliação manual para o que não casa: sem referência, valor menor ou maior, duplicado, estorno e Pix de título cancelado ou renegociado | Cada divergência lista as ações possíveis com registro na trilha: vincular ao título certo, baixar parcial mantendo o saldo, virar crédito para o título seguinte ou devolver e cancelar a baixa. Baixa parcial não estende a licença até o saldo quitar ou haver acordo registrado |

> **Marco de saída da Fase 4:** pagar uma fatura Pix de teste ponta a ponta — QR, pagamento, webhook, baixa, licença estendida — e forçar uma duplicidade e uma divergência de valor para ver a idempotência e a fila manual funcionando.

## Fase 5 — Carteira, indicadores e automação total da régua

**Objetivo:** com o ciclo rodando e a régua observada nas fases anteriores, o vendedor ganha a visão da carteira inteira e os estágios duros deixam de depender de clique — com a flag permitindo voltar atrás.

| ID | Tarefa | Entrega / critério de aceite |
|---|---|---|
| 5.1 | Entregar a receita prevista por mês, separada por periodicidade e por tipo de contagem (assentos e instalações) | Painel bate com a soma dos títulos gerados no mesmo período, sem número digitado |
| 5.2 | Entregar a carteira vencida por faixa de atraso (1 a 15, 16 a 30, 31 a 60, mais de 60 dias) e por estágio da régua | Cada faixa lista os contratos que a compõem; o total das faixas é o total vencido da Fase 1 |
| 5.3 | Entregar a taxa de recuperação (vencido baixado ou renegociado em até 30 dias) e as renovações dos próximos 60 dias, com destaque para os contratos anuais | Taxa calculada das baixas e renegociações reais dos últimos 30 dias; lista de renovações sai dos vencimentos reais dos contratos, ordenada por data |
| 5.4 | Automatizar os estágios 3 (restrito) e 4 (suspenso), por vendedor, atrás de flag própria | Com a flag ligada, o estágio entra na data calculada, sempre após os avisos da tarefa 3.3; com a flag desligada, volta a exigir confirmação (tarefa 2.6) |
| 5.5 | Manter o estágio 5 (cancelado, padrão de 90 dias de atraso) sempre com confirmação humana | Mesmo com a automação total ligada, cancelar contrato exige clique e motivo do vendedor — é a única etapa que nunca automatiza neste cronograma |
| 5.6 | Preparar a campanha de migração de periodicidade (ex.: mensal para anual com desconto) usando os dados reais da carteira | Lista de contratos elegíveis gerada do painel; a mudança de periodicidade vale só do período seguinte, nunca sobre título já gerado |

> **Marco de saída da Fase 5:** painel de carteira conferido contra os títulos, automação dos estágios 3 e 4 ligada para um vendedor em teste por um ciclo completo, sem suspensão indevida registrada na trilha.

### Depois da Fase 5, o que fica para uma decisão futura

- **Portal do cliente final** — ver licenças, faturas e vencimentos com login próprio. Fora deste cronograma, por decisão já tomada: retomar só quando houver cliente final pedindo essa visão.
- **Segundo provedor Pix** — permitir que cada vendedor escolha o seu, sobre a camada da tarefa 4.1.
- **Emissão fiscal dentro do módulo** — hoje a plataforma só registra a referência (tarefa 3.6); emitir NF-e/NFS-e é outro projeto.

## Riscos, dependências e portão de entrada em produção

### Os riscos que o cronograma foi desenhado para conter

| Risco | Como as fases tratam dele |
|---|---|
| Suspender quem não devia | Estágios duros nascem com confirmação humana (2.6), avisos precedem qualquer efeito (3.3) e o cancelamento nunca automatiza (5.5). Um erro aqui custa o cliente do vendedor, não só um registro. |
| Regra de mercado tratada como verdade | Prazos, multa de 2% e juros de 1% ao mês são padrões do planejamento, sem cliente real para validar. Por isso tudo é configuração por contrato (Fase 0), e não valor fixo no código. |
| Pagamento baixado duas vezes ou não baixado | Idempotência do webhook (4.4) e conferência periódica de reserva (4.6): nenhum pagamento depende de um único aviso, e nenhum aviso baixa duas vezes. |
| Vendedor esperando efeito que é do software dele | A fronteira está escrita nas tarefas 2.3 e 2.5: a plataforma devolve status, limite e mensagem; bloquear login, somente leitura e assento de admin são do software do vendedor. Quem integra por usuário precisa ler o status na tela de login desde a Fase 2. |
| Credencial de pagamento vazando | Credenciais criptografadas por vendedor, fora de tela e de log (4.2), com teste e produção separados. |

### Checklist final — só entra em produção quando tudo for verdade

- As 6 periodicidades geram, baixam e estendem a licença corretamente em teste, nos 2 tipos de contagem.
- A régua percorre os estágios 0 a 5 e reverte com a baixa; a compra única quitada nunca entra na régua.
- No por usuário, o login é permitido até X dias e bloqueado depois, com a mensagem de licença suspensa, nos prazos de cada periodicidade.
- Fatura, Pix, webhook, baixa automática e conciliação manual foram testados ponta a ponta no ambiente de teste do provedor, incluindo duplicidade e divergência de valor.
- Todas as automações estão atrás de flag por vendedor e começam desligadas.
- A trilha registra geração, avisos, estágios, baixas, renegociações e conciliações, com origem e motivo.
- Nenhuma licença existente mudou de vigência, quantidade ou status por causa das migrações.

> **Resumo da sequência:** decidir e fundar (0), fazer o núcleo funcionar à mão (1), dar consequência ao atraso com freio humano (2), automatizar cobrança e fatura (3), fechar o ciclo com Pix e conciliação (4) e só então automatizar a régua inteira com a carteira à vista (5). Cada fase é um pull request aprovável por si só — e parar em qualquer uma delas deixa o módulo num estado usável, não pela metade.
