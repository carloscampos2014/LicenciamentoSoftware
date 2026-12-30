# Spec da Fase 1 — Núcleo Financeiro

> **Supersessão registrada em 30/12/2026:** o controle pela flag
> `cliente.modulo_financeiro_ativo` foi removido por decisão de
> Carlos — o financeiro é sempre disponível para toda conta, sem
> liga/desliga. A coluna permanece no banco, sem uso no código.
> As afirmações desta spec sobre flag desligada, módulo inativo e
> D7 como controle de acesso valem só como histórico.


**LicenseManager · Módulo Financeiro de Licenças · Spec-Driven Development**

Contrato gera título, baixa manual estende a licença em exatamente um período. É o mínimo usável do módulo — o controle que substitui a planilha, ainda sem automação.

| Base | Cronograma | Status |
| --- | --- | --- |
| Planejamento financeiro aprovado (PR #267) e spec da Fase 0 (PR #309) | Fase 1, tarefas 1.1 a 1.7 — issues #276 a #282 | 7 de 7 decisões fechadas em 11/12/2026 |

## 1. Contexto e objetivo

A Fase 0 está concluída: decisões 0.1 a 0.5 fechadas, modelo de dados 0.6 aprovado em 11/12/2026 e tarefa 0.7 em produção (PR #310). A migração V012 criou as tabelas `contrato`, `titulo`, `baixa`, `evento_trilha` e `configuracao_regua` — esta última com a coluna de periodicidade e os cinco padrões globais da decisão 0.1 semeados como dados — e a flag `cliente.modulo_financeiro_ativo`, desligada por padrão para todos. Triggers já garantem no banco: baixa maior que o saldo do título é rejeitada, `baixa` e `evento_trilha` são imutáveis (correção só via estorno) e o status do título se mantém sozinho. O encanamento da validação também já está no ar: flag desligada, resultado idêntico ao de hoje; flag ligada e régua em suspensão, a validação devolve licença suspensa (HTTP 422). **O que falta é a parte que o vendedor usa: telas, endpoints e o fluxo manual contrato → título → baixa.** É isso que a Fase 1 constrói.

**Objetivo da Fase 1:** o vendedor cadastra o contrato, o sistema gera o título do período com o valor calculado — nunca digitado — e a baixa manual estende a licença em exatamente um período. Ao final, um contrato de cada periodicidade e de cada tipo de contagem gera o título certo e a baixa estende a vigência em um período, com testes passando no CI (marco de saída do cronograma).

**Modelo de cobrança: pré-pago (modelo Netflix)**, como registrado na Fase 0. O título cobre o período que vai acontecer; a licença só é ativada com a baixa do primeiro título — ou nasce com o período de teste declarado no contrato (decisão 0.4, sugestão de 7 dias definida pelo vendedor).

### Fora de escopo desta fase

- **Automação:** geração automática do título seguinte, avisos e fatura em PDF/link são a Fase 3. Na Fase 1, gerar título é ação manual do vendedor.
- **Pix e conciliação:** cobrança Pix, webhook e baixa automática são a Fase 4. O sandbox do Mercado Pago já existe, mas nenhuma credencial é usada nesta fase; toda baixa é manual.
- **Régua completa:** estágios 0 a 5 calculados, encargos (multa/juros), confirmação do vendedor e renegociação são a Fase 2. Atenção: a *suspensão* pela régua já funciona desde a 0.7 quando a flag está ligada — Carlos confirmou em 11/12/2026 que ela **permanece valendo na Fase 1**; a fase apenas não adiciona estágios nem encargos, que são da Fase 2.
- **Portal do cliente final:** implementação futura, fora do módulo agora. O cliente final não tem login nem tela nesta fase.
- **Emissão fiscal:** o contrato apenas registra a referência fiscal em texto livre; nota fiscal continua fora da plataforma.
- **Indicadores de carteira:** previsão detalhada, faixas de atraso e taxa de recuperação são a Fase 5. A Fase 1 entrega só a previsão simples da tarefa 1.6.

> **Como ler esta spec:** as decisões 0.1 a 0.4 continuam sendo **escolhas do vendedor** no cadastro/contrato dele, com os valores aprovados por Carlos pré-selecionados como sugestão — a Fase 1 é onde essas escolhas aparecem pela primeira vez em tela (seção 4.6). As decisões D1 a D7 da seção 2 foram **fechadas por Carlos em 11/12/2026** e estão registradas com a data em cada item. A D2, em especial, é escolha do vendedor no cadastro do contrato, com a proposta aprovada pré-selecionada como sugestão — no mesmo espírito das decisões 0.1 a 0.4.

## 2. Decisões da Fase 1 — fechadas

Sete decisões de desenho que mudam tela, cálculo ou teste, **fechadas por Carlos em 11/12/2026** e registradas aqui — mesmo portão da Fase 0. A implementação segue estas decisões; qualquer mudança é nova decisão registrada, não detalhe de implementação.

| ID | Decisão | Decisão final (11/12/2026) |
| --- | --- | --- |
| **D1** | Sobre qual licença o contrato pode nascer? E como produto/módulos e cliente final são registrados? | **Só vincular existente:** contrato apenas sobre licença já criada e não vinculada a nenhum contrato; um contrato por licença para sempre |
| **D2** | Primeiro título nasce automático ao salvar o contrato ou por ação manual? Qual o vencimento dele e como o período de teste conta na vigência? | **Escolha do vendedor** no cadastro, proposta pré-selecionada: automático ao salvar, vencimento no início, teste soma à vigência |
| **D3** | Títulos dos períodos seguintes: como o vendedor gera à mão sem duplicar? | Botão “gerar próximo título”, **um período por vez**, vencimento escolhido pelo vendedor; unicidade por período no banco |
| **D4** | Preço unitário é por mês ou por período? Desconto em percentual ou valor? Como arredonda e como parcela a compra única? | Unitário mensal, desconto percentual, arredondamento único em centavos |
| **D5** | Campos da baixa manual: formas de recebimento, data retroativa, parcial, estorno na Fase 1? | Lista fechada de formas; parcial não estende; estorno só Administrador |
| **D6** | Ampliação libera uso na hora ou só no ciclo seguinte? Redução vale quando? | Uso imediato na ampliação; redução só do período seguinte |
| **D7** | Ciclo de vida e acesso: cancelar/encerrar, campos travados após título, telas e menu, papéis, quem liga a flag? | Cancelamento com motivo; papéis em camadas; flag só pela administração |

### D1 — Contrato só sobre licença existente, um por licença para sempre

Carlos rejeitou os caminhos de criar a licença junto com o contrato e de o contrato nascer sem licença. **O vendedor só cria contrato escolhendo uma licença que já existe e ainda não está vinculada a nenhum contrato.** Licença primeiro, contrato depois — sempre.

- **Um contrato por licença, para sempre:** licença cujo contrato foi cancelado ou encerrado não ganha contrato novo; cliente que volta ganha licença nova. A unicidade é garantida no banco sobre `licenca_id` — não apenas um contrato *ativo* por vez.
- **Produto/módulos** vêm da aplicação da licença vinculada; não há escolha separada no cadastro do contrato.
- **Cliente final** é herdado da licença vinculada, com nome/documento gravados como fotografia no contrato.
- Como contrato sempre tem licença, não existe baixa sem vigência para estender: toda quitação tem a licença do contrato para mover.

> **Decisão final (Carlos) — 11/12/2026:** somente vincular licença existente não vinculada a nenhum contrato; um contrato por licença para sempre. Sem criar licença no cadastro do contrato e sem contrato sem licença.

### D2 — Primeiro título e período de teste

No pré-pago, o primeiro título cobre o primeiro período. Perguntas: ele nasce ao salvar o contrato ou o vendedor gera depois? Vence na data de início, no próximo dia de vencimento do contrato ou ao fim do teste? E o teste: a vigência inicial é início + dias de teste e a primeira baixa soma um período a esse fim (teste vira bônus declarado), ou o primeiro período conta da data de início e o teste é só a tolerância para pagar? Carlos fechou a D2 como **escolha do vendedor no cadastro do contrato**, no mesmo espírito das decisões 0.1 a 0.4: a plataforma oferece as opções e a proposta aprovada vem pré-selecionada como sugestão.

> **Decisão final (Carlos) — 11/12/2026:** escolha do vendedor no cadastro do contrato, com esta sugestão **pré-selecionada**: primeiro título **gerado automaticamente ao salvar** o contrato (compra única parcelada: todas as parcelas de uma vez, vencimentos mensais no dia do contrato), vencimento do primeiro título = data de início do contrato, vigência inicial = data de início + dias de teste (sugestão de 7 dias) e cada baixa que quita um título soma exatamente um período ao fim da vigência atual — regra única, sem caso especial, e o vendedor define os dias de teste sabendo que eles somam. O vendedor pode mudar a sugestão no cadastro, inclusive **zerar os dias de teste** ou **gerar o primeiro título manualmente** depois de salvar.

### D3 — Títulos seguintes, gerados à mão sem duplicar

A geração automática com antecedência (padrão de 10 dias) é a Fase 3. Na Fase 1 o vendedor gera o título do próximo período manualmente — e o risco clássico é gerar duas vezes o mesmo período, ou gerar fora de ordem. Carlos fechou a geração **um período por vez**, sem opção de gerar vários títulos de uma vez, e com o **vencimento escolhido pelo vendedor**.

> **Decisão final (Carlos) — 11/12/2026:** botão **“Gerar próximo título”** no detalhe do contrato, gerando **um período por vez** — sem geração em lote de vários períodos. O sistema calcula o próximo período sem título e o valor pelo contrato vigente; **quem escolhe o vencimento do título é o vendedor**, em campo pré-preenchido com o dia do contrato e editável. Unicidade (contrato, período) garantida no banco: clicar duas vezes não duplica. Não gera para contrato cancelado/encerrado nem além de um período à frente do último título gerado. Compra única não tem próximo título.

### D4 — Formação do valor: preço unitário, desconto e arredondamento

A tarefa 1.2 fixa a conta — quantidade × preço unitário, com o desconto da periodicidade, total não editável — mas não diz a unidade do preço. Se o unitário é mensal, o anual multiplica por 12 e o desconto aparece (“12 meses pelo preço de 10”). Se o unitário já é do período, mudar a periodicidade não muda o valor e o desconto perde o sentido. Também falta: desconto em percentual ou em reais, onde arredonda, e como a compra única parcelada divide o total.

> **Decisão final (Carlos) — 11/12/2026:** como proposto. Preço unitário **mensal** por assento/instalação, em centavos. Valor do período = quantidade × unitário mensal × meses da periodicidade × (1 − desconto percentual do contrato), calculado no servidor, com **um único arredondamento** para centavos no resultado final. A tela mostra a conta aberta e o desconto em reais equivalente. Compra única: valor total = quantidade × unitário de compra única × (1 − desconto); parcelada, divide pelo número de parcelas e o resto dos centavos vai na primeira parcela. O título guarda fotografia do valor e dos componentes — mudar preço/desconto depois não altera título já gerado.

### D5 — Baixa manual: campos, parcial e estorno

A tarefa 1.4 pede data, valor recebido e forma de recebimento. A tabela `baixa` já tem origem, observação e quem registrou — mas não uma coluna de forma de recebimento. Faltam ainda: a lista de formas, se a data pode ser retroativa ou futura, o que a baixa parcial faz com a vigência e se o estorno (que o banco já suporta) ganha tela nesta fase.

> **Decisão final (Carlos) — 11/12/2026:** como proposto. Forma de recebimento em **lista fechada** — Pix manual, transferência, boleto, cartão, dinheiro, outro — gravada em coluna nova (migração aditiva, seção 4.2). Data da baixa pode ser retroativa (pagamento recebido ontem, lançado hoje), nunca futura. **Baixa parcial não estende a vigência**: só a quitação do título estende, um período, conforme a política pós-quitação gravada no contrato (escolha do vendedor, sugestão 0.2-A: do fim da vigência atual). Valor acima do saldo continua rejeitado pelo banco — excedente é conciliação da Fase 4. **Estorno entra na Fase 1**, restrito ao AdministradorCliente, com motivo obrigatório: grava lançamento de estorno e recalcula a vigência a partir dos títulos quitados, sem edição manual de data.

### D6 — Quantidade: quando a ampliação e a redução valem no uso

A decisão 0.3 já fechou a cobrança como escolha do vendedor (sugestão A2 + B1: ampliação só entra no próximo título, sem pro-rata; troca de máquina é transferência gratuita). O que ela não diz é o **uso**: ampliou de 5 para 8 assentos no meio do ciclo, a licença passa a aceitar 8 na hora — vendedor financiando o uso extra até o próximo título — ou só quando o título seguinte for gerado/baixado? E a redução: a quantidade da licença cai na hora ou no período seguinte (a cobrança, pela tarefa 1.5, só muda no período seguinte, sem recalcular o já pago)?

> **Decisão final (Carlos) — 11/12/2026:** como proposto. **Ampliação libera o uso na hora** — a quantidade da licença sobe no registro da ampliação; a cobrança segue a regra gravada no contrato (sugestão A2: próximo título já nasce com a quantidade nova; se o vendedor escolheu A1, nasce título pro-rata dos dias restantes). **Redução só vale do período seguinte**, no uso e na cobrança: fica registrada como quantidade pendente e entra quando o próximo título é gerado. Troca de máquina segue o fluxo de instalações existente, sem título, conforme a regra de transferência gravada no contrato (sugestão B1). Toda mudança grava evento de trilha com antes/depois.

### D7 — Ciclo de vida, telas, papéis e a flag

Quatro pontos de contorno: (a) cancelar/encerrar contrato e cancelar título entram na Fase 1 ou esperam a régua (Fase 2)? (b) depois que existe título, quais campos do contrato ainda podem ser editados? (c) onde as telas moram no menu do vendedor e quem pode o quê entre AdministradorCliente, OperadorCliente e Leitor? (d) quem liga a flag do módulo para um vendedor — ele mesmo, em autoatendimento, ou a administração da plataforma?

> **Decisão final (Carlos) — 11/12/2026:** como proposto. (a) **Cancelar contrato e cancelar título aberto entram na Fase 1**, com motivo e trilha; encerrar é o fim natural (compra única quitada, contrato sem próximo período). Cancelar não apaga título baixado nem baixa. (b) Com título gerado, periodicidade, tipo de contagem e data de início **travam**; preço, desconto, quantidade e dia de vencimento editam só para os próximos títulos. (c) Menu **Financeiro** na sidebar, visível só com a flag ligada: Contratos, Títulos e o resumo da tarefa 1.6. Papéis: AdministradorCliente faz tudo (inclusive cancelar, estornar e mudar as escolhas do contrato); OperadorCliente cadastra contrato, gera título, dá baixa e registra ampliação/redução; Leitor só consulta. (d) **Flag ligada só pela administração da plataforma** nesta fase — sem autoatendimento; ligar/desligar não cria nem apaga dado financeiro. Endpoint do módulo com a flag desligada responde como recurso indisponível e a tela direta mostra o módulo inativo, sem vazar dado.

> **Suspensão confirmada na Fase 1:** como a suspensão pela régua já está no encanamento desde a 0.7, ligar a flag para um vendedor com título vencido além do prazo de suspensão já suspende a validação hoje, mesmo sem os estágios e a confirmação da Fase 2. Carlos confirmou em 11/12/2026 que esse comportamento **permanece valendo na Fase 1** — o marco de saída (seção 7) testa suspensão e reversão pela baixa. A Fase 2 adiciona os estágios e a confirmação; não é ela que liga a suspensão.

## 3. Requisitos por tarefa

Cada requisito abaixo amarra a tarefa do cronograma e o critério de aceite da issue correspondente. “Aceite” é o que precisa ser verdade em tela ou em teste para a tarefa ser considerada pronta.

### 1.1 — Cadastrar contrato de licença (issue #276)

- Formulário de contrato com: **seleção de uma licença existente do vendedor ainda não vinculada a nenhum contrato** (decisão D1) — produto/módulos e cliente final são herdados dessa licença e exibidos, não escolhidos à parte —, tipo (assinatura ou compra única), periodicidade, data de início, dia de vencimento, período de teste em dias, valor e desconto (tarefa 1.2), referência fiscal opcional, as escolhas do vendedor das decisões 0.1 a 0.4 pré-selecionadas com as sugestões aprovadas (seção 4.6) e a escolha da D2 sobre o primeiro título e os dias de teste, também pré-selecionada.
- As seis periodicidades salvam: mensal, trimestral, quadrimestral, semestral, anual e compra única. O ciclo aparece **por extenso** na tela e no detalhe — “a cada 4 meses, 3 cobranças por ano” no quadrimestral — nunca só pelo nome.
- Dia de vencimento de 1 a 31; em mês curto, o vencimento cai no último dia do mês, sem deslocar os meses seguintes.
- Ao salvar, o sistema grava a `configuracao_regua` do contrato (inclusive para compra única, que não tem periodicidade para herdar padrão) e o evento de criação na trilha, na mesma transação.
- Contrato só nasce sobre licença existente sem nenhum contrato vinculado, e é **um contrato por licença para sempre** (decisão D1): licença que já teve contrato — ativo, cancelado ou encerrado — não aceita contrato novo. Isolamento por vendedor: contrato de outro vendedor não aparece, não abre e não aceita operação, e licença de outro vendedor não pode ser selecionada.

**Aceite (issue):** tela salva contrato nas 6 periodicidades, com o ciclo por extenso. **Testes:** T1.1.1 a T1.1.3.

### 1.2 — Tipo de contagem, quantidade e valor calculado (issue #277)

- Contrato registra tipo de contagem — por usuário (assentos) ou por instalação (máquinas) —, quantidade contratada (mínimo 1), preço unitário e desconto, conforme a decisão D4.
- Valor do período é **calculado no servidor** a partir de quantidade, unitário, periodicidade e desconto, em centavos inteiros. O campo de valor total não é editável à mão em nenhuma tela nem aceito da requisição.
- A tela mostra a conta aberta: quantidade × unitário × meses, desconto em percentual e em reais, total do período e equivalente mensal.
- Na compra única, o valor é o total da compra; parcelada, o contrato guarda número de parcelas e o valor de cada uma sai da divisão da decisão D4.

**Aceite (issue):** valor do período calculado como quantidade × preço unitário, com o desconto da periodicidade; total não editável. **Testes:** T1.2.1 a T1.2.3.

### 1.3 — Título do período (issue #278)

- Recorrente: um título por período, numerado em sequência dentro do contrato, com período de referência (início/fim), vencimento escolhido pelo vendedor na geração (pré-preenchido com o dia do contrato, decisão D3) e valor fotografado dos componentes vigentes na geração.
- Compra única quitada em uma vez: um título só. Parcelada: um título por parcela, vencimentos mensais no dia do contrato, e a licença nasce **provisória** até a última quitação.
- Situação do título: o banco guarda aberto, baixado e cancelado; a tela exibe também **a vencer** e **vencido**, calculados da data — sem job e sem edição manual de situação. “Renegociado” existe no vocabulário da issue, mas só é produzido na Fase 2 (tarefa 2.7); nesta fase nenhum caminho o grava.
- Geração do primeiro título conforme a escolha do vendedor na D2 (sugestão pré-selecionada: automático ao salvar, vencimento na data de início) e dos seguintes conforme D3 — um período por vez, sem geração em lote, vencimento escolhido pelo vendedor —, com unicidade por período e evento de trilha na geração.

**Aceite (issue):** um título por período no recorrente; um só na compra única; um por parcela na parcelada provisória. **Testes:** T1.3.1 a T1.3.4.

### 1.4 — Baixa manual (issue #279)

- Baixa registra data, valor recebido, forma de recebimento (decisão D5), observação opcional e quem registrou; origem “manual”. A baixa é imutável: correção só por estorno.
- Baixa parcial soma ao título e mantém o saldo visível; **só a quitação estende a vigência**, em exatamente um período, conforme a política pós-quitação gravada no contrato (escolha do vendedor; sugestão 0.2-A: a partir do fim da vigência atual).
- Pagar adiantado acumula: quitar título de período futuro soma o período ao fim da vigência, nunca encurta. Quitar título atrasado reverte a suspensão da validação na consulta seguinte.
- Primeira baixa ativa a licença após o teste (decisão 0.4/D2). Na compra única parcelada, parcela quitada não estende período recorrente; a última quitação torna a licença definitiva e encerra o contrato. Compra única quitada nunca volta a ser cobrada nem entra em régua.
- Todo efeito — baixa, quitação, extensão de vigência, ativação — grava evento de trilha na mesma transação.

**Aceite (issue):** baixa estende a vigência em exatamente 1 período a partir do fim da vigência atual (política sugerida); adiantado acumula; evento na trilha. **Testes:** T1.4.1 a T1.4.6.

### 1.5 — Ampliação e redução de quantidade (issue #280)

- Ampliação e redução são registradas no contrato com quantidade nova, data e motivo, e geram evento de trilha com antes/depois.
- A cobrança segue a regra gravada no contrato, escolha do vendedor na decisão 0.3: sugestão A2, ampliação só entra no próximo título, sem pro-rata; se o vendedor escolheu A1, nasce título pro-rata proporcional aos dias restantes do período. O critério da issue (“pro-rata ou próximo título”) é exatamente essa escolha — não uma regra única da plataforma.
- Redução só vale do período seguinte, no uso e na cobrança (decisão D6), sem recalcular período já pago nem título já gerado.
- Troca de máquina segue a regra de transferência gravada no contrato (sugestão B1: transferência gratuita pelo fluxo de instalações existente, sem título).

**Aceite (issue):** ampliação gera a cobrança definida no contrato; redução só do período seguinte. **Testes:** T1.5.1 a T1.5.3.

### 1.6 — Tela do vendedor (issue #281)

- Lista de contratos com cliente final, periodicidade por extenso, quantidade, valor do período, próximo vencimento e situação; detalhe do contrato com títulos, baixas e trilha.
- Lista de títulos com filtros por situação (aberto, a vencer, vencido, baixado, cancelado), cliente final e vencimento; cada linha mostra valor, saldo em aberto e vencimento. Sem encargos nesta fase — multa e juros são a Fase 2, e a tela não finge valor atualizado.
- Previsão simples de entradas: soma dos títulos em aberto por vencimento — vencidos, próximos 30 dias e mês seguinte — sempre calculada dos títulos, nenhum número digitado.
- Tudo atrás da flag e dos papéis da decisão D7; com a flag desligada, menu, telas e endpoints do módulo não existem para o vendedor.

**Aceite (issue):** vendedor lista o que cada cliente final deve, com vencimento e situação, sem exportar para planilha. **Testes:** T1.6.1 e T1.6.2.

### 1.7 — Testes automatizados do ciclo (issue #282)

- Teste para cada periodicidade cobrindo geração do título, cálculo do valor e extensão da vigência na baixa — os 6 cenários verdes no CI —, nos dois tipos de contagem no marco de saída.
- Os testes da seção 5 entram junto com o código que cobrem; tarefa que muda cálculo sem teste do critério de aceite não está pronta (regra do cronograma).

**Aceite (issue):** 6 cenários de periodicidade verdes no CI. **Testes:** T1.7.1 e a bateria T1.x da seção 5.

## 4. Desenho

### 4.1 Fluxo contrato → título → baixa

1. Vendedor com a flag ligada cadastra o contrato (1.1/1.2) sobre uma licença existente ainda não vinculada a nenhum contrato (D1), escolhendo ou aceitando as sugestões pré-selecionadas das decisões 0.1 a 0.4 e da D2. O sistema grava contrato, configuração da régua do contrato e evento de trilha na mesma transação, vinculando a licença selecionada — um contrato por licença, para sempre.
2. O primeiro título nasce conforme a escolha do vendedor na D2 — na sugestão pré-selecionada, automático ao salvar, com vencimento na data de início. A licença vale pelo período de teste declarado enquanto o primeiro título não é quitado; se o vendedor zerou o teste ou optou por gerar o título manualmente, vale o que ele escolheu no cadastro.
3. Vendedor registra a baixa manual (1.4). Parcial só abate o saldo; quitação estende a vigência em um período e grava os eventos na mesma transação.
4. Período seguinte: vendedor gera o próximo título pelo botão, um período por vez e escolhendo o vencimento (D3), e o ciclo repete. Ampliação/redução (1.5) entram entre um título e outro, sem reescrever título gerado.
5. Compra única: um título ou as parcelas nascem no cadastro; licença provisória até a última quitação, definitiva depois — sem próximo título, sem régua futura.

### 4.2 Migração aditiva (V013, se necessária)

A V012 criou as cinco tabelas com os campos do modelo 0.6. Os requisitos desta fase pedem campos que o modelo não listou nominalmente. A implementação confere coluna a coluna contra a V012 e, para o que faltar, aplica **migração aditiva V013** — só acrescenta coluna anulável/com padrão e índice, sem alterar significado nem dado existente, no mesmo padrão DbUp e com rollback documentado:

| Tabela | Acréscimos previstos | Para quê |
| --- | --- | --- |
| `contrato` | tipo de contagem; preço unitário em centavos; desconto percentual; data de início; número de parcelas; política pós-quitação; regra de ampliação; regra de transferência; política de devolução; cliente_final_id e fotografia de nome/documento herdados da licença vinculada (D1) | Valor calculado (1.2) e escolhas do vendedor gravadas no contrato (0.2, 0.3, 0.4) |
| `titulo` | período de referência (início/fim); número sequencial no contrato; componentes fotografados do valor | Unicidade por período (D3) e conta aberta do título |
| `baixa` | forma de recebimento | Tarefa 1.4 / decisão D5 |
| índices | único (contrato, período); único sobre `licenca_id` em contrato; vencimento e situação para a lista 1.6 | Não duplicar título nem contrato por licença — um por licença, para sempre (D1) |

Dinheiro continua em centavos inteiros, datas de vigência e vencimento sem hora, e nenhum prazo da régua vira constante de código: a suspensão que já existe lê a `configuracao_regua` vigente do contrato.

### 4.3 Vigência derivada dos títulos quitados

A extensão de vigência não é edição manual de data: ela é consequência dos títulos quitados. Baixa que quita, estorno e primeira ativação recalculam o fim da vigência a partir do início, do teste e dos períodos quitados, na mesma transação do lançamento — assim, estornar desfaz exatamente o que a baixa fez, sem deriva acumulada. A licença continua sendo a vigência técnica que a validação lê; o financeiro é quem a move, sempre com evento de trilha.

### 4.4 Endpoints

API do vendedor, autenticada como o restante da gestão, com o vendedor sempre vindo da identidade — nunca do corpo da requisição. Todos atrás da flag: flag desligada, o módulo responde como indisponível (decisão D7) e nenhum dado financeiro é exposto.

| Endpoint | Uso | Papel mínimo (D7) |
| --- | --- | --- |
| `GET /api/financeiro/contratos` | Lista com filtros (situação, cliente final, periodicidade) | Leitor |
| `POST /api/financeiro/contratos` | Cadastra contrato sobre licença existente sem contrato, grava escolhas e régua, vincula a licença e gera o primeiro título conforme a escolha do vendedor (D2) | OperadorCliente |
| `GET /api/financeiro/contratos/{id}` | Detalhe: contrato, licença, próximo título, saldo | Leitor |
| `PUT /api/financeiro/contratos/{id}` | Edita campos liberados (D7); travados são rejeitados | AdministradorCliente |
| `POST /api/financeiro/contratos/{id}/cancelar` | Cancela com motivo, sem apagar histórico | AdministradorCliente |
| `POST /api/financeiro/contratos/{id}/quantidade` | Ampliação/redução (1.5), com efeito conforme D6 | OperadorCliente |
| `POST /api/financeiro/contratos/{id}/titulos/gerar-proximo` | Gera o próximo título, um período por vez, com o vencimento escolhido pelo vendedor no corpo da requisição, sem duplicar período (D3) | OperadorCliente |
| `GET /api/financeiro/titulos` | Lista com situação exibida calculada e saldo | Leitor |
| `POST /api/financeiro/titulos/{id}/cancelar` | Cancela título aberto, com motivo | AdministradorCliente |
| `POST /api/financeiro/titulos/{id}/baixas` | Baixa manual (1.4); quitação estende a vigência | OperadorCliente |
| `POST /api/financeiro/baixas/{id}/estorno` | Estorno com motivo; recalcula vigência | AdministradorCliente |
| `GET /api/financeiro/resumo` | Previsão simples e vencidos (1.6) | Leitor |
| `GET /api/financeiro/contratos/{id}/trilha` | Eventos do contrato e dos títulos, em ordem | Leitor |

### 4.5 Telas do vendedor

- **Menu Financeiro** na sidebar (ao lado de Clientes, Aplicações e Licenças), visível só com a flag ligada: Contratos, Títulos e Resumo.
- **Novo contrato:** formulário único começando pela seleção da licença existente ainda não vinculada a nenhum contrato (D1) — produto e cliente final aparecem herdados dela —, com a conta do valor aberta ao lado, ciclo da periodicidade por extenso, o bloco “regras do contrato” com as escolhas 0.1 a 0.4 pré-selecionadas (seção 4.6) e a escolha da D2 sobre primeiro título e dias de teste, também pré-selecionada.
- **Detalhe do contrato:** dados, licença vinculada com vigência atual, títulos com situação e saldo, botão gerar próximo título (um por vez, com campo de vencimento pré-preenchido e editável — D3), registrar baixa, ampliação/redução, cancelar — e a trilha completa.
- **Títulos:** lista filtrável do que cada cliente final deve, com vencimento e situação; baixa registrada a partir da linha ou do detalhe.
- **Resumo:** vencidos, a vencer em 30 dias e previsão do mês seguinte, calculados dos títulos em aberto.

Sem tela para o cliente final, sem fatura e sem Pix nesta fase. A validação da licença não ganha campo novo: status, prazo X e limites continuam sendo a fronteira da Fase 0.

### 4.6 As escolhas do vendedor aparecem no cadastro

A Fase 1 é onde as decisões 0.1 a 0.4 viram tela. No bloco “regras do contrato”, cada escolha vem **pré-selecionada com a sugestão aprovada por Carlos** e o vendedor pode mudar antes de salvar; o que vale é o que ficou gravado no contrato:

| Decisão | Sugestão pré-selecionada | Onde grava |
| --- | --- | --- |
| 0.1 Prazos da régua | Proporcionais: mensal suspende em 15 dias, anual em 60, intermediários da tabela da Fase 0 | `configuracao_regua` do contrato, versionada |
| 0.2 Pós-quitação | Novo período conta do fim da vigência anterior | Política no contrato |
| 0.3 Quantidade | A2 + B1: ampliação no próximo título; troca de máquina é transferência gratuita | Regras no contrato |
| 0.4 Compra única e ativação | B + D: devolução proporcional no cancelamento; contrato nasce com teste declarado, sugestão de 7 dias | Política e dias de teste no contrato |

A escolha da D2 — primeiro título automático ao salvar ou gerado manualmente, e quantos dias de teste somam à vigência — também é do vendedor neste cadastro, com a sugestão aprovada pré-selecionada (automático, vencimento no início, 7 dias); ele pode mudar, inclusive zerar o teste.

Mudar a régua depois cria nova versão da configuração, nunca sobrescreve a anterior. Mudar as demais escolhas vale só para títulos e efeitos futuros, com evento de trilha — título já gerado e período já pago não são recalculados.

### 4.7 Trilha de auditoria

Todo efeito financeiro ou de status grava `evento_trilha` na mesma transação, com ator (vendedor identificado, sistema), descrição e dados antes/depois. Eventos mínimos desta fase:

| Evento | Quando |
| --- | --- |
| Contrato criado / editado / cancelado / encerrado | Cadastro, edição de campo liberado, cancelamento com motivo, compra única quitada |
| Licença vinculada ao contrato | Cadastro do contrato sobre licença existente sem contrato (D1) |
| Título gerado / cancelado | Primeiro título, próximo título, pro-rata da ampliação A1, cancelamento com motivo |
| Baixa registrada / título quitado / estorno | Baixa parcial, quitação e estorno com motivo |
| Vigência estendida / recalculada | Quitação, primeira ativação e estorno |
| Quantidade ampliada / reduzida | Tarefa 1.5, com antes/depois e quando vale |
| Regra do contrato alterada | Régua (nova versão) e escolhas 0.2 a 0.4 |

> **Fronteira, de novo:** nada nesta fase cria cadastro, papel ou login de usuário do software do vendedor, bloqueia login diretamente ou mostra tela dentro do produto do cliente final. A plataforma conhece contrato, título, baixa, licença, quantidade, vencimento e status — e devolve status, prazo X e limites na validação. Quem bloqueia e quem mostra a mensagem de licença suspensa é o software do vendedor.

## 5. Testes

Testes numerados por tarefa, executados no CI junto com o código que cobrem. Cálculo (valor, vencimento, vigência) nunca entra sem o teste do seu critério de aceite.

| Teste | Cenário e resultado esperado | Cobre |
| --- | --- | --- |
| T1.1.1 | Salvar contrato nas 6 periodicidades; ciclo por extenso conferido, inclusive quadrimestral “a cada 4 meses, 3 cobranças por ano”. | 1.1 |
| T1.1.2 | Dia de vencimento 31 em fevereiro cai no último dia do mês e volta a 31 em março. | 1.1 |
| T1.1.3 | Contrato salvo grava configuração da régua própria (inclusive compra única), escolhas 0.2 a 0.4 e evento de criação na mesma transação; contrato de outro vendedor é invisível. Licença que já tem contrato — ativo, cancelado ou encerrado — é rejeitada para contrato novo: um contrato por licença, para sempre. | 1.1, D1 |
| T1.2.1 | Valor do período = quantidade × unitário × meses × (1 − desconto), com um arredondamento em centavos; total enviado na requisição é ignorado/rejeitado. | 1.2, D4 |
| T1.2.2 | Mesmo contrato mensal e anual: anual mostra desconto equivalente e título fotografado não muda quando o preço do contrato muda depois. | 1.2 |
| T1.2.3 | Compra única parcelada: soma das parcelas é o total, resto dos centavos na primeira. | 1.2, D4 |
| T1.3.1 | Recorrente gera um título por período, numerado, com período de referência e o vencimento escolhido pelo vendedor na geração. | 1.3, D3 |
| T1.3.2 | Gerar próximo título duas vezes não duplica o período e gera um período por vez, sem lote; vencimento fora do dia do contrato é aceito porque quem escolhe é o vendedor; contrato cancelado não gera. | 1.3, D3 |
| T1.3.3 | Compra única: um título só; parcelada: um por parcela e licença provisória até a última quitação. | 1.3 |
| T1.3.4 | Situação exibida: título aberto futuro é “a vencer”, vencido ontem é “vencido”, sem gravar situação manual; nenhum caminho grava “renegociado”. | 1.3 |
| T1.4.1 | Baixa que quita estende a vigência em exatamente um período, em cada periodicidade recorrente. | 1.4, 1.7 |
| T1.4.2 | Pagar adiantado acumula períodos; pagar atrasado segue a política gravada no contrato (sugestão: fim da vigência anterior). | 1.4, 0.2 |
| T1.4.3 | Baixa parcial não estende; complementar quita e estende uma vez só; acima do saldo é rejeitada. | 1.4, D5 |
| T1.4.4 | Primeira baixa ativa após o teste; sem baixa, vigência inicial é só o teste declarado. Com a escolha do vendedor zerando o teste, não há dias extras; com primeiro título manual, nenhum título nasce ao salvar. | 1.4, 0.4, D2 |
| T1.4.5 | Estorno de baixa que quitou reabre o título e recalcula a vigência; baixa original permanece, imutável. | 1.4, D5 |
| T1.4.6 | Título vencido além da suspensão com flag ligada devolve licença suspensa na validação; baixa que quita reverte na consulta seguinte. Flag desligada, mesmo título não muda a validação. | 1.4, 0.7 |
| T1.5.1 | Ampliação com regra A2 não gera título no ciclo e o próximo nasce com a quantidade nova; com A1, gera pro-rata dos dias restantes. | 1.5, 0.3 |
| T1.5.2 | Redução não recalcula período pago nem título gerado; vale do próximo título. | 1.5, D6 |
| T1.5.3 | Troca de máquina com regra B1 transfere a instalação sem gerar título. | 1.5, 0.3 |
| T1.6.1 | Lista de títulos por cliente final com vencimento, situação e saldo; filtros conferem com os títulos gravados. | 1.6 |
| T1.6.2 | Resumo (vencidos, 30 dias, mês seguinte) bate com a soma dos títulos em aberto; flag desligada esconde menu e endpoints respondem indisponível; Leitor não escreve e Operador não cancela nem estorna. | 1.6, D7 |
| T1.7.1 | Matriz do marco de saída: contrato de cada periodicidade e de cada tipo de contagem gera título, baixa e vigência estendida em um período — verde no CI. | 1.7 |

## 6. Riscos da fase

| Risco | Como esta spec o trata |
| --- | --- |
| **Suspender quem não devia** — a suspensão já está ativa desde a 0.7 quando a flag liga, antes dos estágios e avisos da Fase 2/3. | Flag só pela administração (D7), régua como configuração versionada por contrato, baixa reverte na consulta seguinte (T1.4.6) e trilha de cada efeito. Ativar a flag é ato consciente, contrato a contrato conferido. |
| **Vigência errada por baixa/estorno** — somar período duas vezes ou não desfazer no estorno. | Vigência derivada dos títulos quitados e recalculada na mesma transação (seção 4.3); parcial não estende; testes T1.4.1 a T1.4.5. |
| **Título duplicado ou fora de ordem** na geração manual. | Botão que gera um período por vez, vencimento escolhido pelo vendedor e unicidade (contrato, período) no banco (D3, T1.3.2). |
| **Valor divergente** entre tela, título e contrato por desconto ou arredondamento. | Conta única no servidor, um arredondamento, componentes fotografados no título (D4, T1.2.1). |
| **Regra do vendedor virar regra da plataforma** — sugestão pré-selecionada tratada como imposição. | Escolhas 0.1 a 0.4 gravadas no contrato e editáveis pelo vendedor; testes cobrem a alternativa (A1, política pós-quitação) e não só a sugestão. |
| **Vazamento entre vendedores** em tela ou endpoint novo. | Vendedor sempre da identidade autenticada, isolamento testado (T1.1.3) e flag desligada sem exposição (T1.6.2). |
| **Escopo escorregar** para automação, fatura ou Pix antes da hora. | Fora de escopo nomeado na seção 1; geração manual, baixa manual e sem encargos nesta fase. |

## 7. Marco de saída da Fase 1

A Fase 1 só está concluída quando, em teste, **um contrato de cada periodicidade e de cada tipo de contagem gera os títulos, um deles é baixado e a vigência estende em exatamente um período** — com a bateria T1.x verde no CI, a flag provada nos dois estados nas telas novas e a trilha completa do ciclo. Sem esse marco, a Fase 2 não começa. A partir daqui o controle já substitui a planilha, mesmo sem automação.

### Checklist de aprovação

- ☑ Decisões D1 a D7 fechadas por Carlos em 11/12/2026 e registradas nesta spec
- ☐ Requisitos 1.1 a 1.7 aprovados contra as issues #276 a #282
- ☐ Desenho aprovado: fluxo, migração aditiva, endpoints, telas, papéis e flag
- ☐ Testes T1.x aprovados como critério de verificação da fase
- ☐ Marco de saída executado em teste e registrado

## 8. Próximos passos

1. Decisões D1 a D7 fechadas por Carlos em 11/12/2026 e registradas nesta spec, incluindo a confirmação de que a suspensão pela régua permanece valendo na Fase 1.
2. Spec aprovada sobe em Markdown para a documentação do projeto no GitHub (mesmo caminho das specs anteriores).
3. Implementação em branch e PR por grupo de tarefas da fase, merge só com aprovação de Carlos e CI verde. Cada PR traz `Close #número` no corpo, para a issue da tarefa fechar sozinha no merge.
4. Cumprido o marco de saída, escreve-se a **spec da Fase 2** — régua de inadimplência e efeito na licença — no mesmo formato.

Documento: Spec da Fase 1 — Núcleo Financeiro do Módulo Financeiro de Licenças (LicenseManager). Base: planejamento financeiro aprovado (PR #267), cronograma validado (PR #268), spec da Fase 0 (PR #309) e fundação em produção (PR #310). Decisões 0.1 a 0.4 são escolhas do vendedor com sugestões pré-selecionadas; 0.5, Mercado Pago, é a decisão da plataforma e só entra na Fase 4. Cobrança pré-paga (modelo Netflix). Decisões D1 a D7 fechadas por Carlos em 11/12/2026: D1 somente contrato sobre licença existente não vinculada, um por licença para sempre; D2 escolha do vendedor no cadastro com sugestão pré-selecionada; D3 um título por vez com vencimento escolhido pelo vendedor; D4 a D7 como proposto. Suspensão pela régua confirmada como comportamento vigente na Fase 1.
