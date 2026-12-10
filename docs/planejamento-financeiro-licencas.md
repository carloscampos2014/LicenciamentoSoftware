# Planejamento Financeiro de Licenças — Periodicidades e Inadimplência

Como o cliente que vende licenças controla, dentro da própria plataforma, o que cada cliente final deve, em que ritmo paga — mensal, trimestral, quadrimestral, semestral, anual ou compra única — e o que acontece com a licença quando o pagamento atrasa.

> **Para quem é este plano.** Para o cliente do LicenseManager: a software house ou o revendedor que vende a licença ao cliente final e precisa controlar o financeiro dessa venda sem sair da plataforma. A plataforma em si continua gratuita para quem a usa; o financeiro descrito aqui é o do negócio do vendedor, não uma cobrança da plataforma.

## O que este documento define

- As seis periodicidades de pagamento e como cada uma gera títulos, renova a licença e muda o risco de inadimplência.
- O eixo da quantidade: licença por usuário (assentos) e por instalação (máquinas), como o preço se forma — quantidade × preço unitário × periodicidade — e o que muda na cobrança e na inadimplência em cada tipo.
- A régua de inadimplência: o que acontece com a licença em cada estágio do atraso — aviso, restrição, suspensão e cancelamento — e como o pagamento reverte cada estágio. No tipo por usuário, o login é permitido no início do atraso e, depois de X dias, é bloqueado com a mensagem de licença suspensa. A plataforma devolve o status da licença; quem aplica esse status na tela é o software do vendedor.
- A carência por periodicidade: quanto tempo de tolerância faz sentido para um mensal e para um anual, que não são o mesmo contrato.
- O caso especial da compra única: quitada, ela nunca volta a ser cobrada; parcelada, nasce como licença provisória.
- O módulo de faturas, Pix e conciliação: título vira fatura, Pix é cobrado por provedor na conta do vendedor e pagamento confirmado dá baixa automática e estende a licença.
- O que o sistema precisa registrar e um caminho de implantação em fases, com as decisões que fecham o plano.

> **A resposta à pergunta que faltava:** o período de quatro meses chama-se **quadrimestral** — três cobranças por ano. Ele aparece neste plano ao lado das demais periodicidades, com régua e carência próprias.

*Relação com o documento anterior: este plano aprofunda o "Controle Financeiro de Contas a Receber" já entregue; aqui o foco é a periodicidade, a ligação entre atraso e licença e o módulo de faturas, Pix e conciliação.*

## 1. O financeiro mora dentro do LicenseManager, não numa planilha paralela

O ponto de partida deste plano é uma decisão de desenho: o controle financeiro das licenças vendidas vive dentro da mesma plataforma que emite e valida as licenças. O vendedor não exporta nada para uma planilha nem confere pagamento num sistema e licença em outro. Quem deve, quanto deve e qual licença está em risco aparecem na mesma tela.

Para isso funcionar, três registros precisam estar ligados desde o nascimento:

- **Contrato de licença** — o acordo com o cliente final: produto e módulos, tipo de contagem (por usuário ou por instalação, quando aplicável), quantidade contratada, valor do período, periodicidade, dia de vencimento e a política de inadimplência combinada.
- **Título a receber** — a cobrança de cada período. Um contrato recorrente gera um título por período; a compra única gera um título só (ou um por parcela, se for parcelada).
- **Licença** — a vigência técnica que o sistema valida. Ela avança quando o título do período é baixado e recua pelos estágios da régua quando o título vence sem pagamento.

```
Contrato → Título do período → Baixa (pagamento) → Licença vigente
```

### Princípios que valem para todas as periodicidades

- **Nenhuma regra escondida.** Carência, multa, juros e o efeito do atraso sobre a licença constam do contrato e são mostrados ao cliente final antes da primeira cobrança.
- **Atraso aperta em estágios, nunca de uma vez.** Nenhum atraso de poucos dias desliga um sistema em produção. A régua da Seção 5 é progressiva e configurável por contrato.
- **Inadimplência não apaga registro.** Suspender é mudar o status da licença, não destruir informação: o histórico do contrato, dos títulos e das validações permanece no LicenseManager mesmo após o cancelamento. Os dados que o cliente final tem dentro do software do vendedor são desse software — a plataforma não os guarda nem os apaga.
- **Pagamento reverte.** Baixado o título vencido, a licença volta ao estado normal de forma automática, sem depender de alguém lembrar de liberar.
- **Tudo fica registrado.** Cada geração de título, aviso, mudança de estágio e baixa guarda data, origem (automática ou manual) e motivo.
- **Fronteira da plataforma.** O LicenseManager conhece licença, quantidade contratada de assentos ou instalações, vencimento e status. Ele não conhece os usuários, os logins nem os papéis do software do vendedor — esse cadastro vive no software dele, não aqui. Por isso a plataforma devolve status e limites na validação; o que esse status provoca dentro do software do cliente final é decisão dele.

## 2. Seis periodicidades, seis ritmos de caixa

A periodicidade é a escolha comercial central do contrato: ela define quantas vezes por ano o cliente final paga, quantos títulos o sistema gera e quanto esforço de cobrança cada contrato exige. As seis opções abaixo cobrem do recorrente curto à venda definitiva.

| Periodicidade | Cobranças por ano | Como funciona | Vantagem para o vendedor | Risco principal |
|---|---|---|---|---|
| **Mensal** | 12 | Um título por mês, licença renovada mês a mês. | Caixa constante e previsível; ticket de entrada baixo atrai o cliente final. | Maior esforço de cobrança e mais chances de atraso; inadimplência aparece cedo e com frequência. |
| **Trimestral** | 4 | Um título a cada 3 meses. | Equilíbrio entre recorrência e esforço: 4 cobranças por ano. | Um único atraso trava um trimestre inteiro de receita. |
| **Quadrimestral** | 3 | Um título a cada 4 meses. | Ritmo intermediário pouco comum, útil para alinhar com ciclos de faturamento do cliente final. | É a periodicidade menos conhecida: exige explicação clara no contrato para não ser confundida com trimestral. |
| **Semestral** | 2 | Um título a cada 6 meses. | Pouca cobrança, valor por título maior. | Receita concentrada em dois momentos do ano; atraso pesa o dobro. |
| **Anual** | 1 | Um título por ano, em geral com desconto sobre a soma dos mensais. | Receita antecipada, custo de cobrança mínimo e cliente comprometido por 12 meses. | Renovação vira um evento crítico: perder o cliente no vencimento anual zera o contrato. |
| **Compra única** | 1 (definitiva) | Pagamento único, sem recorrência: licença perpétua ou de vigência longa definida em contrato. | Receita integral imediata e nenhum custo de cobrança futura. | Sem receita recorrente: atualizações e suporte precisam estar precificados na venda ou vendidos à parte. |

> **Quadrimestral não é trimestral.** Trimestral = a cada 3 meses (4 vezes ao ano). Quadrimestral = a cada 4 meses (3 vezes ao ano). Como os dois nomes se parecem, a tela do contrato deve mostrar sempre o ciclo por extenso — "a cada 4 meses, 3 cobranças por ano" — e nunca só o nome da periodicidade.

A periodicidade pode mudar na renovação — do mensal para o anual com desconto, por exemplo. A mudança vale a partir do período seguinte, nunca sobre títulos já gerados.

Periodicidade é o eixo do tempo; a próxima seção trata do eixo da quantidade.

## 3. Quantidade é o outro eixo: por usuário e por instalação

Periodicidade diz quando se paga; o tipo de licença diz por quanto se paga. São dois eixos independentes, que se combinam no mesmo contrato: uma licença pode ser mensal por usuário, anual por instalação, ou de compra única nos dois tipos. A conta do título é sempre a mesma:

```
Quantidade contratada × Preço unitário × Periodicidade = Valor do período
```

### Por usuário — cobra por assento

- **Unidade:** cada assento é um usuário do software do vendedor autorizado pelo contrato — por exemplo, 10 assentos a um preço unitário por usuário, por período.
- **O que a plataforma sabe:** a quantidade contratada e o limite que ela devolve na validação. O cadastro de quem são esses usuários, seus logins e seus papéis vive no software do vendedor; a plataforma não tem papel de usuário do software do cliente.
- **Ampliação no meio do ciclo:** aumentar assentos gera cobrança da diferença proporcional ao tempo restante do período (pro-rata) ou só entra no título seguinte — a regra é do contrato e fica registrada nele, nunca decidida caso a caso sem registro.
- **Redução:** diminuir assentos vale a partir do período seguinte; o período já pago não é recalculado.

### Por instalação — cobra por máquina

- **Unidade:** cada instalação é uma máquina registrada na plataforma — é o tipo em que a contagem passa diretamente pelo LicenseManager, no registro da instalação.
- **Ampliação e troca:** uma máquina nova é uma instalação nova, cobrada como no item de assentos acima. Trocar de máquina pode ser transferência da instalação existente ou compra de outra — a regra é do contrato do vendedor, e a plataforma registra qual das duas foi aplicada.

### Na inadimplência, cada tipo aperta onde a plataforma alcança

- **Por instalação:** a plataforma alcança direto — a partir do estágio de tolerância, ela recusa o registro de novas instalações. As já registradas seguem durante a carência e, na suspensão, a validação delas devolve o status de licença suspensa.
- **Por usuário:** no início da inadimplência, o login continua permitido — nos estágios de vencido, tolerância e restrito, a validação devolve o status de pendência e o usuário entra, com aviso se o software exibir esse retorno. Depois de X dias de atraso, a licença entra em suspensão e o login passa a ser bloqueado, com a mensagem de licença suspensa para o usuário. X é configurável no contrato e corresponde ao prazo de suspensão da Seção 6 (carência + período restrito, conforme a periodicidade). Quem executa o bloqueio na tela é o software do vendedor, ao ler o status "suspensa" devolvido na validação — o cadastro de usuários e logins vive nele, não no LicenseManager —, mas o efeito planejado para o cliente final, neste tipo, é esse: primeiro entra, depois de X dias não entra mais e vê o aviso de suspensão. Baixado o título, o login volta a ser liberado.

## 4. Cada período pago libera exatamente um período de licença

A regra que liga financeiro e licença é simples de explicar ao cliente final: a licença vale pelo período que foi pago. Pagou um mês, a licença vale um mês; pagou um ano, vale um ano. Não há vigência "no escuro" nem licença vencendo antes da cobrança correspondente.

### Como o ciclo gira

- **Geração antecipada do título.** O título do próximo período nasce antes do fim da vigência atual — padrão sugerido: 10 dias antes do vencimento — para o cliente final receber a cobrança com tempo de pagar.
- **Dia de vencimento fixo.** O contrato guarda o dia de vencimento escolhido (por exemplo, dia 10). Nos períodos maiores, o mesmo dia se repete a cada ciclo: trimestral vence nos meses 1, 4, 7 e 10; quadrimestral, nos meses 1, 5 e 9; semestral, nos meses 1 e 7; anual, no mesmo mês todo ano.
- **Baixa estende a vigência.** Quando o título é pago, a licença ganha exatamente um período a partir do fim da vigência atual — pagar adiantado acumula tempo, nunca encurta.
- **Sem pagamento, a vigência não anda.** Vencido o período sem baixa, a licença entra na régua de inadimplência da Seção 5. O tempo de atraso não é "perdoado" depois: quitado o título, o novo período conta a partir da quitação ou do fim da vigência, conforme a política do contrato — e essa escolha precisa estar escrita nele.
- **Primeira ativação.** A licença só é ativada com a baixa do primeiro título, ou nasce em modo de teste por um prazo curto e declarado (por exemplo, 7 dias) enquanto o primeiro pagamento não cai. Nunca nasce plena "para cobrar depois".

### Desconto por antecipação de período

Periodicidades longas costumam carregar desconto sobre o valor mensal de referência — é o incentivo para o cliente final antecipar caixa ao vendedor. O plano não fixa percentuais: o desconto é um campo do contrato, exibido ao lado da periodicidade ("anual: 12 meses pelo preço de 10", por exemplo, se o vendedor assim configurar). O que o sistema garante é a conta: o valor do título sai da periodicidade, da quantidade contratada e do desconto registrados, nunca de um valor digitado por fora.

## 5. Inadimplência aperta a licença em estágios, nunca de uma vez

Desligar o sistema de um cliente final por um atraso de três dias destrói a relação comercial e a chance de receber. Não cobrar nunca, por outro lado, transforma a licença recorrente em cortesia permanente. A régua abaixo resolve os dois extremos: cada estágio aumenta a pressão, sempre com aviso antes do efeito, e qualquer estágio é revertido pela baixa do título vencido. O efeito da plataforma é o status devolvido na validação — e, em instalações, a recusa de novos registros. No por usuário: login permitido nos estágios iniciais e, depois de X dias, bloqueado com a mensagem de licença suspensa, quando o software aplica o status "suspensa" na tela de login.

| Estágio | Quando entra | Efeito na licença | Comunicação e cobrança |
|---|---|---|---|
| **0 · A vencer** | Antes do vencimento | Nenhum. Licença plena. | Aviso amigável com o título e o vencimento (padrão: 5 dias antes e no dia). |
| **1 · Vencido** | 1 dia de atraso | Nenhum efeito de uso. Por usuário, login permitido; a validação devolve o aviso de pendência. | Cobrança direta com link de pagamento; multa e juros passam a contar. |
| **2 · Tolerância** | Dentro da carência do contrato | Uso mantido; por usuário, login permitido. A plataforma recusa novas instalações e sinaliza que a quantidade não pode ser ampliada. | Segundo aviso, com a data da restrição e, no por usuário, do bloqueio de login. |
| **3 · Restrito** | Fim da carência | A plataforma devolve o status "restrita". Por usuário, o login ainda é permitido, com aviso reforçado da suspensão que se aproxima. Somente leitura só existe se o software do vendedor traduzir esse status assim. | Aviso formal com o valor atualizado (multa + juros) e a data exata da suspensão — o X do por usuário. |
| **4 · Suspenso** | Carência + restrição (= X dias no por usuário) | A validação devolve o status "suspensa". Por usuário, o login é bloqueado e o usuário vê a mensagem de licença suspensa — bloqueio executado pelo software ao ler esse status. | Contato direto do vendedor; proposta de renegociação com novo vencimento. |
| **5 · Cancelado** | Atraso prolongado (padrão sugerido: 90 dias) | Contrato encerrado. A licença não é reativada por pagamento simples — exige novo contrato. | Encerramento comunicado por escrito; dívida continua registrada e cobrável. |

### Encargos do atraso

Os encargos seguem o padrão usual de mercado no Brasil, sempre exibidos no contrato: multa de 2% sobre o valor do título e juros de 1% ao mês, calculados pro rata por dia de atraso. O sistema recalcula o valor devido a cada dia e mostra a composição (principal, multa, juros) em qualquer tela de cobrança — nada de valor fechado sem explicação.

### Renegociação

Um título vencido pode ser renegociado: novo vencimento, parcelamento do atrasado ou junção com o período seguinte. A renegociação devolve a licença ao estágio normal assim que o novo acordo é registrado — não é preciso esperar a primeira parcela dele cair. O histórico guarda o título original como "renegociado", nunca apagado.

### A régua por tipo de licença

- **Por instalação:** os estágios aparecem direto na plataforma — do estágio 2 em diante ela recusa novas instalações, e no estágio 4 a validação de cada máquina registrada devolve o status de suspensa.
- **Por usuário:** nos estágios 1 a 3, o login é permitido — a validação devolve pendência, tolerância ou "restrita" e o usuário entra. No estágio 4, depois de X dias de atraso, a validação devolve "suspensa" e o login é bloqueado, com a mensagem de licença suspensa exibida ao usuário pelo software do vendedor. X é o prazo de suspensão do contrato (Seção 6): por exemplo, 15 dias no mensal e 60 dias no anual, sempre configurável.

### Em resumo: o que sai da plataforma — e o que não sai

**Sai da plataforma:** o status da licença em cada estágio (plena, aviso, tolerância, restrita, suspensa, cancelada), a quantidade contratada de assentos ou instalações, o vencimento, o prazo X do por usuário, a mensagem-padrão de licença suspensa que acompanha o status "suspensa" e a recusa de registrar instalações além do contrato ou durante a inadimplência.

**Não sai da plataforma:** gerenciar o cadastro de usuários, impedir por conta própria a criação de usuários, colocar o software em somente leitura ou manter um assento de admin para o cliente pagar e regularizar. O LicenseManager não tem papel de usuário do software do cliente. O bloqueio de login do estágio 4, no por usuário, também é executado pelo software do vendedor — mas, diferente do somente leitura, ele é o comportamento planejado e esperado da integração: ao receber "suspensa", o software barra o login e mostra a mensagem de licença suspensa.

**Consequência prática para o vendedor:** quem vende licença por usuário precisa prever, desde a integração com o SDK, a leitura dos status na tela de login: permitir a entrada nos estágios iniciais e bloquear com a mensagem de suspensão depois de X dias. Sem essa leitura, o bloqueio não acontece. Quem vende por instalação já tem, na plataforma, o efeito mais direto: o controle do registro de máquinas.

## 6. A carência acompanha o tamanho do período

Aplicar a mesma tolerância a um contrato mensal e a um anual distorce os dois lados: 30 dias de carência num mensal significam um mês inteiro de uso gratuito; 7 dias num anual punem com o mesmo peso quem pagou um ano inteiro de uma vez. A regra deste plano é proporcional: quanto maior o período contratado, maior a carência padrão. Os valores abaixo são os padrões sugeridos — cada contrato pode ajustar os seus, dentro de limites que o vendedor define para a própria carteira. No tipo por usuário, a coluna "Suspensão a partir de" é o X deste plano: é nesse dia de atraso que o login, permitido até então, passa a ser bloqueado com a mensagem de licença suspensa.

| Periodicidade | Carência padrão (uso pleno) | Status restrito por | Suspensão a partir de | Leitura da regra |
|---|---|---|---|---|
| **Mensal** | 7 dias | +8 dias | 15 dias de atraso | Ciclo curto, tolerância curta: o próximo título já está nascendo. |
| **Trimestral** | 10 dias | +10 dias | 20 dias de atraso | Um trimestre de receita em jogo pede contato rápido, mas sem desligar cedo. |
| **Quadrimestral** | 15 dias | +15 dias | 30 dias de atraso | Mesma lógica do semestral, um degrau abaixo. |
| **Semestral** | 15 dias | +15 dias | 30 dias de atraso | Seis meses pagos por ciclo justificam um mês de régua antes de suspender. |
| **Anual** | 30 dias | +30 dias | 60 dias de atraso | Quem antecipa um ano tem a maior tolerância — e a renovação é trabalhada desde 60 dias antes do vencimento. |
| **Compra única** | — | — | — | Quitada, não há atraso futuro possível. Parcelada, segue a regra da Seção 7. |

> O cancelamento (estágio 5) não segue a carência: ele depende do atraso total, não da periodicidade. O padrão sugerido é 90 dias de atraso contados do vencimento mais antigo em aberto, para qualquer contrato recorrente — tempo suficiente para a régua inteira rodar e para a renegociação ser tentada.

Dois cuidados valem para todas as linhas da tabela. Primeiro: feriados e fins de semana não mudam o vencimento financeiro, mas nenhum estágio restritivo (3, 4 ou 5) entra em vigor num dia sem aviso prévio em dia útil — o cliente final precisa ter chance real de pagar antes do efeito. Segundo: a régua inteira consta do contrato e dos avisos de cobrança do vendedor, com a data exata de cada próximo estágio — o cliente final não tem, por enquanto, uma plataforma própria onde consultar isso; um portal para ele ver as próprias licenças e faturas é implementação futura, fora deste plano. Surpresa, aqui, é defeito do processo, não estratégia de cobrança.

## 7. Compra única é o caso especial: sem recorrência, sem suspensão por atraso futuro

Na compra única, o cliente final paga uma vez e a licença é dele — perpétua, ou com vigência longa e fixa definida em contrato (por exemplo, atualizações incluídas por 12 meses, uso sem prazo). Esse desenho muda completamente a relação com a inadimplência:

- **Quitada, acabou a cobrança.** Não existe título futuro, logo não existe atraso futuro: nenhuma régua se aplica a uma compra única baixada. Suspender uma licença perpétua quitada por qualquer motivo financeiro posterior seria quebrar o contrato de venda.
- **Parcelada, a licença nasce provisória.** Se a compra única for dividida (por exemplo, em 3 ou 6 parcelas mensais), a licença entra como provisória até a última baixa: funciona plenamente, e a validação devolve esse status provisório junto do saldo restante e da próxima parcela. O atraso de uma parcela segue a régua da Seção 5 com a carência do contrato mensal equivalente.
- **Por quantidade, a quitação é por unidade.** Por usuário, cada assento quitado é definitivo — um assento novo é uma compra única nova. Por instalação, cada máquina quitada é definitiva; trocar de máquina segue a regra de transferência do contrato (Seção 3), não uma nova cobrança automática.
- **Cancelamento por falta de pagamento devolve o que foi pago conforme o contrato.** Se as parcelas param e o contrato é cancelado no estágio 5, a licença provisória é encerrada. A política de devolução parcial (por exemplo, retenção proporcional ao tempo de uso) precisa estar escrita no contrato de venda — o sistema registra o acerto, não decide por ele.
- **Receita futura vem de outros produtos, não de ameaça.** Sem recorrência, o que o vendedor pode vender depois é suporte, atualização de versão ou novos módulos — como contratos separados, cada um com sua periodicidade. A licença comprada não é refém dessas vendas.

> **Resumo da diferença:** nas periodicidades recorrentes, a inadimplência aperta a licença porque existe um próximo período a pagar. Na compra única, a inadimplência só existe enquanto houver parcela — e some para sempre na quitação.

## 8. O que o sistema precisa registrar

O desenho abaixo é o mínimo para a régua funcionar sem intervenção manual. Ele se apoia nos conceitos do documento de contas a receber (venda, título, parcela, baixa) e acrescenta o que a periodicidade e a inadimplência exigem.

### No contrato de licença

- Periodicidade — mensal, trimestral, quadrimestral, semestral, anual ou compra única, com o ciclo exibido por extenso.
- Tipo de contagem e quantidade — por usuário (assentos) ou por instalação (máquinas), a quantidade contratada, o preço unitário, a regra de ampliação no meio do ciclo (pro-rata ou próximo período) e, por instalação, a regra de transferência de máquina.
- Valor do período e desconto — de onde cada título nasce, sem digitação por fora.
- Dia de vencimento e antecedência de geração do próximo título.
- Carência e prazos da régua — os dias de cada estágio, partindo dos padrões da Seção 6, incluindo, no por usuário, o prazo X do bloqueio de login e a mensagem de licença suspensa.
- Política pós-quitação do atraso — se o novo período conta do fim da vigência ou da data da baixa.
- Multa e juros — percentuais do contrato, com os tetos usuais como padrão.

### No título e na licença

- Título por período, ligado ao contrato e ao período que ele libera, com situação própria (aberto, a vencer, vencido, baixado, renegociado, cancelado).
- Estágio atual da licença (plena, aviso, tolerância, restrita, suspensa, cancelada, provisória de compra única) calculado a partir dos títulos — nunca editado à mão sem registro de motivo.
- Trilha de eventos: geração, avisos enviados, mudanças de estágio, baixas e renegociações, cada um com data e origem.
- Instalações registradas, ligadas à licença — é o único cadastro de "quem usa" que a plataforma mantém. Assentos são quantidade contratada e limite devolvido na validação; a identidade dos usuários fica no software do vendedor.
- Visão do vendedor: títulos em aberto, valor atualizado com encargos detalhados, quantidade em uso contra a contratada e data do próximo estágio da régua. O cliente final não tem essa visão na plataforma — o portal dele é implementação futura, fora deste plano por enquanto; hoje ele recebe a cobrança e os avisos do vendedor e sente a licença apenas pela validação dentro do software que comprou.

### Indicadores que o vendedor acompanha

- Receita prevista por mês, separada por periodicidade e por tipo de contagem (assentos e instalações) — é ela que mostra o efeito de migrar clientes do mensal para o anual.
- Carteira vencida por faixa de atraso (1–15, 16–30, 31–60, mais de 60 dias) e por estágio da régua.
- Taxa de recuperação: quanto do vencido foi baixado ou renegociado em até 30 dias.
- Renovações dos próximos 60 dias, com destaque para os contratos anuais.

## 9. Faturas, Pix e conciliação: o título vira cobrança

Sim, é possível — e os três itens formam um módulo só, encaixado sobre o título a receber das seções anteriores. O título continua sendo o registro financeiro interno; a fatura é a apresentação dele para o cliente final, o Pix é o meio de cobrança dessa fatura e a conciliação é o que fecha o ciclo: pagamento confirmado vira baixa automática e a licença é estendida sem intervenção manual.

### A fatura é o título, apresentado ao cliente final

- **Geração:** nasce junto com o título do período, na mesma antecedência (padrão sugerido: 10 dias antes do vencimento, Seção 4), com numeração sequencial própria por vendedor. Renegociação, segunda via e cancelamento geram nova versão ou fatura substituta — a original nunca é editada por cima.
- **Conteúdo:** dados do vendedor (emissor) e do cliente final, contrato e período de referência, itens com a conta aberta — licença e módulos, e, quando aplicável, quantidade × preço unitário de assentos ou instalações —, desconto da periodicidade, vencimento, valor total e, se vencida, a composição de multa e juros da Seção 5.
- **Cobrança embutida:** a fatura já carrega o meio de pagamento do período — QR Code Pix e código copia e cola (e o link de pagamento do provedor, quando houver) — para o cliente final pagar a partir da própria fatura, sem pedir os dados de novo ao vendedor.
- **Entrega sem portal:** como o cliente final ainda não tem plataforma própria (implementação futura, fora deste plano), a fatura é gerada em PDF e em link pela plataforma e entregue pelos canais do vendedor — e-mail, mensagem ou envio manual. Quem recebe vê a fatura completa; não precisa de login no LicenseManager para isso.

> **Fatura de cobrança não é nota fiscal.** A fatura deste módulo é o documento de cobrança do título. A obrigação fiscal do vendedor — NF-e, NFS-e ou recibo, conforme o caso dele — continua sendo emitida no sistema ou no provedor que ele já usa para isso. A plataforma apenas registra, quando o vendedor quiser, a referência desse documento fiscal ligada à fatura, para os dois não se perderem um do outro.

### Status da fatura acompanham o título

Emitida, enviada, paga, vencida, renegociada ou cancelada: a fatura não tem vida própria separada do título. Baixou o título, a fatura aparece como paga; entrou na régua de inadimplência, a fatura vencida mostra o valor atualizado com encargos. É a mesma informação em duas leituras — a interna, do vendedor, e a externa, do cliente final.

### Pix na conta do vendedor e conciliação automática

**Pix por provedor, com o dinheiro fora da plataforma**

- **Integração com provedor de pagamento:** a cobrança Pix é criada pela API de um provedor — Asaas e Mercado Pago são os exemplos mais comuns para esse porte no Brasil. O desenho prevê uma camada de integração única, para o vendedor usar o provedor que escolher sem reescrever o módulo.
- **A conta é do vendedor:** cada vendedor conecta a própria conta do provedor e o Pix cai direto nela. O dinheiro não passa pelo LicenseManager, que também não recebe nem guarda dado de cartão — o que é de pagamento fica todo com o provedor.
- **Credenciais por vendedor:** chave de API e segredo do webhook de cada vendedor ficam guardados criptografados, separados por conta, com ambiente de testes e de produção distintos. Sem credencial ativa, o módulo gera a fatura sem Pix e a baixa volta a ser manual.

```
Título → Fatura → Cobrança Pix no provedor → Webhook de pagamento → Baixa automática → Licença estendida
```

**Conciliação: o pagamento encontra o título sozinho**

- **Casamento automático:** cada cobrança nasce com identificador próprio (referência e txid da cobrança Pix). Quando o webhook do provedor confirma o pagamento, o sistema valida a assinatura do evento, localiza o título por esse identificador, confere o valor e dá a baixa — estendendo a vigência da licença e revertendo o estágio da régua, como na Seção 4.
- **Idempotência e retentativa:** o mesmo webhook pode chegar mais de uma vez; o registro do evento garante que ele baixa o título uma vez só. Se o webhook falhar ou atrasar, uma conferência periódica com o provedor (consulta das cobranças do dia) recupera o que faltou — nenhum pagamento depende de um único aviso.
- **O que não casa, cai em fila manual:** pagamento sem referência, valor menor ou maior que o devido, pagamento duplicado, Pix de título já cancelado ou renegociado e estorno posterior. Esses casos vão para uma tela de conciliação do vendedor, com as ações registradas em trilha: vincular o pagamento ao título certo, baixar parcial e manter o saldo em aberto, transformar o excedente em crédito para o título seguinte, ou devolver e cancelar a baixa.
- **Baixa parcial não finge quitação:** pagou parte, a licença só avança quando o saldo do período é quitado — ou quando o vendedor registra acordo sobre o restante. O valor que falta continua visível, com encargos recalculados sobre ele.

**Resultado para o vendedor:** o caminho normal — fatura emitida, Pix pago, baixa dada, licença renovada — acontece sem toque manual. O trabalho humano fica só onde ele é necessário: nas divergências que a conciliação automática não resolveu.

## 10. Implantação em fases e decisões em aberto

### Fase 1 — O essencial, com régua manual assistida

- Contrato com as seis periodicidades e os dois tipos de contagem (por usuário e por instalação), títulos por período a partir da quantidade contratada e baixa manual ou por confirmação de pagamento.
- Estágios calculados pelo sistema, mas aplicados com confirmação do vendedor nos estágios 3 a 5 — no começo, nada é suspenso automaticamente.
- Tela do vendedor no LicenseManager: títulos, valores, quantidades e datas da régua. Sem portal do cliente final nesta fase.

### Fase 2 — Automação da cobrança

- Avisos automáticos nos marcos da régua, geração automática do título seguinte e aplicação automática dos estágios 1 e 2.
- Fatura gerada a partir do título (Seção 9), em PDF e link, entregue pelos canais do vendedor — ainda sem portal do cliente final.
- Renegociação registrada no sistema, com reativação imediata da licença.

### Fase 2B — Pix e conciliação

- Integração com o primeiro provedor de pagamento, credenciais por vendedor criptografadas e cobrança Pix (QR Code e copia e cola) embutida na fatura, com o recebimento direto na conta do vendedor.
- Webhook com validação de assinatura, idempotência e conferência periódica de reserva; baixa automática do título com extensão da licença e reversão da régua.
- Tela de conciliação manual para as divergências: sem referência, valor divergente, duplicado, estorno e pagamento de título cancelado ou renegociado.

### Fase 3 — Carteira e previsão

- Indicadores da Seção 8: previsão por periodicidade, carteira vencida por faixa e renovações próximas.
- Campanha de migração (mensal para anual com desconto) com os dados reais da carteira.
- Estágios 3 e 4 também automáticos, depois de a régua provar que funciona sem sustos.

### Decisões que fecham o plano

- Os prazos da Seção 6 estão certos? E qual é o X do por usuário — dias até bloquear o login — em cada periodicidade?
- Quitado um título atrasado, o novo período conta do fim da vigência antiga ou da data do pagamento?
- A licença nova nasce só após a primeira baixa, ou com um período de teste declarado? De quantos dias?
- Na compra única parcelada cancelada por falta de pagamento, qual é a política de devolução?
- Aumentar quantidade no meio do ciclo cobra pro-rata ou só no título seguinte? E trocar de máquina, por instalação, é transferência gratuita ou nova compra?
- A reação ao status "restrita" é recomendação do LicenseManager ou decisão de cada vendedor?
- Qual provedor de pagamento entra primeiro (por exemplo, Asaas ou Mercado Pago) — e o vendedor poderá escolher o seu, ou a plataforma padroniza um só no início?
- Pagamento a maior vira crédito automático para o título seguinte? E a baixa parcial mantém a licença no estágio atual até quitar o saldo?
- A referência do documento fiscal (NF-e/NFS-e) será só registrada na fatura, ou a emissão fiscal entra no módulo em fase posterior?

> **Estado deste plano:** é um desenho, não uma validação. Como ainda não há cliente vendendo licenças pela plataforma, os prazos e percentuais aqui são padrões de mercado e bom senso de cobrança — a confirmar com os primeiros vendedores reais antes de virarem regra automática no sistema.

Com as decisões acima fechadas, o plano está pronto para virar especificação de implementação: contrato, título, fatura, cobrança Pix, conciliação e régua de inadimplência como um módulo único dentro do LicenseManager, seguindo o fluxo de sempre — branch, PR e aprovação do merge.
