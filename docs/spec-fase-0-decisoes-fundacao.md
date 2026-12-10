# Spec da Fase 0 — Decisões e Fundação Técnica

**LicenseManager · Módulo Financeiro de Licenças · Spec-Driven Development**

A primeira spec do projeto. Nenhuma linha do módulo financeiro é escrita sobre uma regra em aberto: a Fase 0 fecha as decisões, registra as respostas e deixa a base de dados pronta para contrato, título e baixa.

| Documento base | Cronograma | Status |
| --- | --- | --- |
| Planejamento financeiro aprovado (14 páginas, PR #267) | Implementação validada por Carlos (10 páginas, 6 fases, 41 tarefas, PR #268, merge f53c3da) | 5 de 5 decisões fechadas em 10/12/2026 |

## 1. Contexto e objetivo

O LicenseManager já controla licenças, assentos, instalações, vencimento e status. O módulo financeiro adiciona a camada comercial dessa operação: contratos de venda de licenças, títulos a receber (incluindo cobrança Pix), baixas de pagamento e a régua de inadimplência que altera o status da licença conforme o atraso. Antes de construir qualquer uma dessas peças, cinco decisões de regra de negócio precisam de resposta registrada — porque cada uma delas muda o modelo de dados, os cálculos e os testes das fases seguintes.

**Objetivo da Fase 0:** ao final, cada decisão de 0.1 a 0.5 tem resposta registrada neste documento, o modelo de dados da tarefa 0.6 está definido e a migração e a flag da tarefa 0.7 estão aplicadas e provadas em ambiente de teste. As decisões **0.1 a 0.5 já foram fechadas por Carlos em 10/12/2026**. A implementação das fases seguintes só começa com esta spec fechada, e a verificação de cada fase é feita contra a sua spec.

**Modelo de cobrança: pré-pago (modelo Netflix)**, confirmado por Carlos em 10/12/2026. O título cobre o período que vai acontecer, não o que passou: o título do próximo período nasce 10 dias antes do vencimento, o cliente paga, e a baixa estende a licença por exatamente um período a partir do fim da vigência atual. A licença só é ativada com a baixa do primeiro título — ou nasce com um período de teste declarado (decisão 0.4). E por isso existe a régua de inadimplência: quem não paga até o vencimento entra no novo período sem ter pago.

### Fora de escopo desta fase

- **Portal do cliente final** (o cliente do vendedor consultando as próprias licenças): implementação futura, não faz parte desta fase nem do módulo agora.
- **Segundo provedor Pix:** a Fase 0 escolhe um único provedor; o segundo entra, se entrar, em fase própria.
- **Emissão fiscal:** o módulo apenas registra a referência do documento fiscal emitido por fora; não emite nota.
- Nenhuma tela nova de cobrança, nenhuma cobrança real e nenhum dinheiro movimentado nesta fase.

> **Como ler esta spec — correção registrada em 10/12/2026:** as decisões **0.1 a 0.4 não são decisões da plataforma**. As opções existem para o **vendedor escolher no cadastro/contrato dele**; os valores aprovados por Carlos abaixo são apenas as **sugestões que já vêm pré-selecionadas** no cadastro, e o vendedor pode mudar qualquer uma delas. A **0.5 é a única decisão da plataforma**: qual provedor Pix a plataforma integra primeiro — o vendedor depois só conecta a conta dele no provedor disponível. Decisão fechada: **Mercado Pago**. Os dias de teste da 0.4 são campo do contrato, definido pelo vendedor; a sugestão padrão pré-selecionada é de **7 dias**, e o vendedor pode mudar no contrato dele.

## 2. Decisão 0.1 — Prazos da régua por periodicidade

A régua de inadimplência tem três marcos contados a partir do vencimento do título: a **carência** (licença segue ativa, sem restrição), o **período restrito** (licença em estado de atenção, com aviso ao vendedor e ao cliente) e a **suspensão**, quando a licença passa ao status suspensa. Para licenças controladas **por usuário**, existe ainda o prazo **X**: o número de dias de atraso a partir do qual o status devolvido na validação autoriza o software do vendedor a bloquear o login (ver fronteira na seção 9).

### Opções

- **A — Prazos únicos para todas as periodicidades:** simples, mas trata igual quem paga todo mês e quem pagou um ano inteiro.
- **B — Prazos proporcionais à periodicidade:** quanto maior o período pago, maior a tolerância. Parte dos padrões já registrados no planejamento: mensal suspende com 15 dias e anual com 60 dias.
- **C — Prazos livres por contrato, sem tabela padrão:** flexibilidade total, mas cada venda vira uma negociação e um risco de erro.

> **Sugestão aprovada por Carlos — 10/12/2026**
>
> Opção **B**, com a tabela abaixo como padrão inicial. Os valores intermediários são proporcionais entre os extremos do planejamento (15 dias no mensal, 60 dias no anual). A tabela é **configuração por contrato** (tarefa 0.6), nunca valor fixo no código: o vendedor pode ajustar a régua de cada contrato sem nova versão do sistema. No cadastro do vendedor, a opção B já vem **pré-selecionada como sugestão** — ele pode mudar.

| Periodicidade | Carência (dias) | Período restrito (dias) | Suspensão (dias) | X por usuário (dias) |
| --- | --- | --- | --- | --- |
| Mensal | 0 a 5 | 6 a 14 | 15 | 15 |
| Trimestral | 0 a 7 | 8 a 24 | 25 | 25 |
| Quadrimestral | 0 a 10 | 11 a 34 | 35 | 35 |
| Semestral | 0 a 10 | 11 a 44 | 45 | 45 |
| Anual | 0 a 15 | 16 a 59 | 60 | 60 |

Leitura: no mensal, um título vencido há 10 dias está em período restrito; com 15 dias, a licença suspende. O X por usuário acompanha o dia da suspensão na proposta; Carlos pode desacoplar os dois valores se quiser bloquear login antes ou depois da suspensão formal.

**Decisão final (Carlos):** Opção **B** — prazos proporcionais, tabela acima como sugestão pré-selecionada. **Data: 10/12/2026.**

### Critério de aceite e testes — 0.1

- **Aceite:** tabela de prazos registrada neste documento, com decisão final preenchida e assinada; nenhum prazo existe apenas em conversa.
- **Teste T0.1.1:** para cada periodicidade, um título vencido em cada faixa (carência, restrito, suspensão) produz o status esperado na consulta da licença.
- **Teste T0.1.2:** alterar a régua de um contrato muda o status calculado sem alterar o código nem os demais contratos.

## 3. Decisão 0.2 — Política pós-quitação do atraso

Quando um título em atraso é pago (baixa registrada), a licença volta a ficar ativa. A pergunta que muda o contrato inteiro é: **de onde conta o novo período de vigência?**

### Opções

- **A — Do fim da vigência anterior:** o período é contínuo; quem pagou 20 dias atrasado "perde" esses dias, porque o relógio nunca parou. Premia quem paga em dia.
- **B — Da data da baixa:** o cliente recebe o período integral a partir do pagamento. Mais generoso, mas o atraso vira extensão gratuita de uso na carência e no período restrito.
- **C — Híbrida:** até um limite de atraso conta da vigência anterior; além dele, da baixa. Mais difícil de explicar e de testar.

> **Sugestão aprovada por Carlos — 10/12/2026**
>
> Opção **A**: o novo período conta do fim da vigência anterior, de forma contínua. É a regra mais previsível para o contas a receber, evita premiar o atraso e mantém a data de aniversário do contrato estável. Regularização de períodos já vencidos segue a política comercial do vendedor fora do sistema. No cadastro do vendedor, a opção A já vem **pré-selecionada como sugestão** — ele pode mudar.

**Decisão final (Carlos):** Opção **A** — período contínuo a partir do fim da vigência anterior. **Data: 10/12/2026.**

### Critério de aceite e testes — 0.2

- **Aceite:** regra única registrada, igual para todas as periodicidades.
- **Testes:** T0.2.1 — título mensal vencido há 20 dias e baixado hoje gera vigência terminando um mês após o fim da vigência anterior (opção A). T0.2.2 — baixa em dia e baixa em atraso produzem a mesma data de aniversário no ciclo seguinte.

## 4. Decisão 0.3 — Quantidade no meio do ciclo

Clientes mudam de tamanho durante a vigência: mais assentos, instalações ou troca de máquina.

### Opções

- **Ampliação — A1 pro-rata:** cobra o proporcional do período restante no ato, em título próprio. **A2 no título seguinte:** simples, mas o vendedor financia o uso extra.
- **Troca de máquina — B1 transferência:** muda de máquina sem custo, mesmo assento. **B2 nova compra:** cada máquina nova é instalação cobrável.

> **Sugestão aprovada por Carlos — 10/12/2026**
>
> A proposta original era **A1 + B1** (ampliação com pro-rata no ato). Carlos escolheu outra combinação: **ampliação no título seguinte (A2)** — o assento ou instalação extra só entra no próximo título, sem cobrança pro-rata no ciclo atual — e **troca de máquina como transferência (B1)**, sem custo: a licença é por instalações ativas, não por máquina. A instalação antiga é desativada na mesma operação, sem exceder o contratado. No cadastro do vendedor, **A2 + B1** já vem **pré-selecionado como sugestão** — ele pode mudar.

**Decisão final (Carlos):** **A2 + B1** — ampliação só no título seguinte, troca de máquina é transferência gratuita. **Data: 10/12/2026.**

### Critério de aceite e testes — 0.3

- **Aceite:** as duas respostas registradas; nenhuma cobrança pro-rata no ciclo atual.
- **Testes:** T0.3.1 — ampliar de 5 para 8 assentos no meio do ciclo mensal não gera título no ciclo atual; o próximo título nasce com 8 assentos. T0.3.2 — transferir instalação mantém a contagem, desativa a máquina antiga e não gera título.

## 5. Decisão 0.4 — Compra única parcelada e primeira ativação

Nem toda venda é assinatura: uma compra única pode ser parcelada. Se o cliente para de pagar, o que acontece com a licença e com o que já foi pago? E quando a licença nasce?

### Opções

- **Cancelamento — A:** licença suspensa pela régua (0.1) e, esgotado o prazo máximo do vendedor, cancelada; valores já baixados **não são devolvidos**, porque o uso ocorreu. **B:** devolução proporcional ao período não usado, com custo e disputa sobre o que é "uso".
- **Nascimento — C:** licença só após a baixa do primeiro título. **D:** licença nasce na venda, com **período de teste declarado** em contrato, e só continua após a primeira baixa.

> **Sugestão aprovada por Carlos — 10/12/2026**
>
> A proposta original era **A + D** (sem devolução). Carlos escolheu outra combinação: **devolução proporcional (B)** ao período não usado no cancelamento por inadimplência — condição escrita no contrato gerado pelo sistema — e **licença nascendo na venda com período de teste declarado (D)** (campo obrigatório, em dias), para o cliente instalar e validar antes do primeiro vencimento. Sem baixa ao fim do teste, a licença segue o fluxo normal da régua: nenhuma regra paralela. Os **dias de teste são definidos pelo vendedor no contrato**; a sugestão padrão pré-selecionada é de **7 dias** — o vendedor pode mudar esse valor no contrato dele. No cadastro do vendedor, **B + D** já vem **pré-selecionado como sugestão** — ele pode mudar.

**Decisão final (Carlos):** **B + D** — devolução proporcional ao período não usado, e a licença nasce na venda com período de teste declarado. **Data: 10/12/2026.** Dias de teste: 7 dias como sugestão pré-selecionada, definidos pelo vendedor no contrato — ele pode mudar.

### Critério de aceite e testes — 0.4

- **Aceite:** devolução e nascimento registrados; o texto do contrato reflete a política escolhida.
- **Testes:** T0.4.1 — compra única em 3 parcelas, segunda vencida além da régua: licença suspensa, primeira parcela baixada, com devolução proporcional ao período não usado. T0.4.2 — licença válida no período de teste sem baixa; vencido o teste sem baixa, entra na régua de 0.1.

## 6. Decisão 0.5 — Primeiro provedor Pix

### Opções

| Critério | Asaas | Mercado Pago |
| --- | --- | --- |
| Foco | Cobrança recorrente e contas a receber de empresas | Ecossistema amplo de pagamentos e marketplace |
| Pix e boleto | Ambos, com cobrança e notificação próprias | Ambos, via checkout e API |

> **Decisão aprovada por Carlos — 10/12/2026**
>
> Começar pelo **Mercado Pago**: Carlos já tem conta pessoal no Mercado Pago e não tem empresa — a proposta anterior de começar pelo Asaas fica substituída. Com a conta pessoal, dá para criar a aplicação e as credenciais de teste sem CNPJ nem empresa. A integração nasce atrás de uma interface própria de provedor, para um segundo provedor entrar depois sem reescrever título e baixa. A Fase 0 entrega a **conta de teste (sandbox) criada e as credenciais no cofre de segredos**, nunca em código ou documento.
>
> O que o Mercado Pago exige para usar (só conta de teste nesta fase; conta real só depois e por vendedor): conta no Mercado Pago, aplicação criada no Mercado Pago Developers, credenciais de teste (Public Key e Access Token) geradas junto com a aplicação, mais contas de teste de vendedor e comprador para simular o Pix. O Asaas fica como referência para um segundo provedor futuro.

**Decisão final (Carlos):** **Mercado Pago** — primeiro provedor Pix da plataforma. **Data: 10/12/2026.** Entrega da Fase 0: conta de teste (sandbox) criada e credenciais guardadas no cofre de segredos, nunca em código ou documento.

### Critério de aceite e testes — 0.5

- **Aceite:** provedor registrado; conta sandbox ativa; nenhuma credencial em repositório ou documento.
- **Testes:** T0.5.1 — cobrança no sandbox retorna identificador gravado no título. T0.5.2 — busca automatizada por segredos no repositório não encontra chave do provedor.

## 7. Fundação técnica 0.6 — Modelo de dados

Cinco tabelas novas sustentam todo o módulo financeiro. Nenhuma tabela existente de licenças é alterada em significado: o financeiro referencia a licença, não a redefine. Valores monetários em centavos (inteiro), datas de vigência em data (sem hora) e todos os prazos da régua como dados — nunca constantes no código.

| Tabela | Campos principais |
| --- | --- |
| **contrato** | id; vendedor_id; cliente (nome, documento, contato); licenca_id; tipo (assinatura ou compra única); periodicidade; valor do período; quantidade contratada (assentos/instalações); dia de vencimento; período de teste em dias; status (ativo, suspenso, cancelado, encerrado); referência fiscal (texto livre, apenas registro); criado_em. |
| **título** | id; contrato_id; número da parcela/período; tipo (período, pro-rata, parcela de compra única); valor; vencimento; status (aberto, baixado, vencido, cancelado); provedor e identificador externo da cobrança Pix; código/QR Pix; criado_em. |
| **baixa** | id; titulo_id; valor baixado; data da baixa; origem (webhook do provedor, manual pelo vendedor, teste); identificador da transação no provedor; observação; registrado_por; criado_em. Baixa é imutável: correção é um novo lançamento de estorno, nunca edição. |
| **evento de trilha** | id; contrato_id e/ou titulo_id; tipo do evento (criação, cobrança emitida, baixa, mudança de status da licença, ampliação, transferência, cancelamento); descrição; ator (sistema, vendedor, webhook); dados antes/depois em JSON; criado_em. É a trilha de auditoria de tudo que a régua e as baixas fizeram. |
| **configuração da régua** | id; contrato_id (com padrão por vendedor e padrão global); dias de carência; dias até restrito; dias até suspensão; prazo X por usuário; vigência da configuração (de/até); criado_em. Alterar a régua cria nova versão, não sobrescreve a anterior. |

**Relações:** um contrato pertence a um vendedor e gera uma licença; um contrato tem muitos títulos; um título tem zero ou mais baixas (baixa parcial é permitida no modelo, com o título só virando "baixado" quando a soma cobre o valor); todo efeito financeiro ou de status gera um evento de trilha na mesma transação.

### Critério de aceite e testes — 0.6

- **Aceite:** as cinco tabelas criadas pela migração com chaves estrangeiras, índices por contrato e por vencimento, e restrição que impede baixa maior que o saldo do título sem registro de excedente.
- **Teste T0.6.1:** criar contrato, título e baixa em teste e consultar a trilha: os três eventos aparecem na ordem e com o ator correto.
- **Teste T0.6.2:** tentar gravar prazo da régua diretamente como constante não existe como caminho — toda consulta de status lê a configuração vigente do contrato (teste com dois contratos com réguas diferentes produzindo status diferentes na mesma data).
- **Teste T0.6.3:** baixa parcial seguida de baixa complementar fecha o título; baixa além do valor é rejeitada.

## 8. Fundação técnica 0.7 — Migração V012 e flag do módulo

### Migração V012

A migração **V012** cria as cinco tabelas da tarefa 0.6 seguindo a numeração e o padrão DbUp já usados no projeto. Ela é aplicada **primeiro em ambiente de teste** e tem uma garantia central: **não altera vigência, quantidade ou status de nenhuma licença existente**. Nenhuma licença ganha contrato retroativamente; contratos nascem de vendas novas ou de cadastro explícito do vendedor.

- Script idempotente no padrão do projeto, com rollback documentado (remoção das tabelas novas, sem tocar nas existentes).
- Antes e depois da aplicação em teste, um relatório compara contagem de licenças e a soma de vigência, quantidade e status por licença: diferença exigida é zero.

### Flag do módulo financeiro por vendedor

- Flag **por vendedor, desligada por padrão** para todos, inclusive vendedores existentes.
- Com a flag **desligada**, nenhuma tela muda, nenhum menu aparece e **nenhuma validação de licença muda**: a resposta da validação é idêntica a de hoje.
- Com a flag **ligada**, o vendedor acessa contratos, títulos e baixas, e a validação passa a considerar a régua do contrato ativo da licença.
- Ligar e desligar a flag não cria nem apaga dados financeiros já registrados.

### Critério de aceite e testes — 0.7

- **Aceite:** V012 aplicada em teste com relatório de comparação zerado e flag provada nos dois estados.
- **Teste T0.7.1:** snapshot das licenças antes da V012 comparado ao depois: vigência, quantidade e status idênticos, licença por licença.
- **Teste T0.7.2:** com a flag desligada, validar uma licença com título vencido (em teste) retorna exatamente o mesmo resultado de antes do módulo.
- **Teste T0.7.3:** ligar a flag para um vendedor não altera a experiência de outro vendedor com a flag desligada.

## 9. A fronteira correta do sistema

> **O LicenseManager não bloqueia login de ninguém.** A plataforma não conhece os usuários do software do vendedor, não cria cadastro nem papel para eles e não exibe tela dentro do produto do cliente. Quem decide bloquear e quem mostra a mensagem é o software do vendedor, usando o que a validação devolve.

| O LicenseManager faz | O software do vendedor faz |
| --- | --- |
| Conhece licença, assentos, instalações, vencimento e status. | Conhece seus próprios usuários, papéis e telas. |
| Na validação, devolve o status da licença: **ativa, em carência, suspensa** — e, para licenças por usuário, o **prazo X** e o limite contratado. | Com o status suspenso (ou X vencido), bloqueia o login e exibe a mensagem de licença suspensa do seu jeito. |
| **Por instalação:** recusa novas instalações além da quantidade contratada. | Apresenta ao seu cliente a recusa e orienta a ampliação. |
| **Por usuário:** apenas devolve limite e status; não conta nem bloqueia usuários. | Conta seus usuários e aplica o limite devolvido. |

Esta fronteira já foi corrigida por Carlos e vale como regra de arquitetura, não como detalhe de implementação: qualquer requisito futuro que faça a plataforma criar usuário do software do cliente, bloquear login diretamente ou exibir mensagem dentro do produto do vendedor está fora desta fronteira e exige nova decisão registrada.

### Exemplo de ponta a ponta

1. O título do contrato vence e atravessa carência e período restrito sem baixa.
2. No dia da suspensão definido na configuração da régua, o status da licença passa a suspensa e o evento fica na trilha.
3. Na próxima validação, a API devolve status suspensa, o prazo X e o limite contratado.
4. O software do vendedor, com essa resposta, bloqueia o login dos seus usuários e exibe a sua mensagem de licença suspensa.
5. Registrada a baixa, o status volta a ativa conforme a decisão 0.2, e a validação seguinte já devolve ativa.

### Critério de aceite da fronteira

- **Aceite:** nenhum endpoint, tabela ou tela desta fase cria, lista ou bloqueia usuário do software do cliente; a resposta de validação carrega apenas status, prazo X e limites da licença.
- **Teste TF.1:** inspecionar a resposta de validação de uma licença suspensa: campos presentes são status, X e limites — nenhum campo de usuário.
- **Teste TF.2:** licença por instalação no limite recusa a instalação seguinte; licença por usuário no limite continua validando e apenas devolve o limite.

## 10. Riscos da fase

| Risco | Como esta spec o trata |
| --- | --- |
| **Suspender quem não devia** — um erro de régua ou de baixa derruba o cliente de um vendedor em produção. | Flag desligada por padrão, migração provada sem tocar licenças, régua como configuração versionada por contrato e trilha de auditoria de cada mudança de status, para reverter e explicar qualquer suspensão. |
| **Regra de mercado tratada como verdade** — prazos e políticas variam por segmento; fixar a proposta no código congela um chute. | Tudo que é regra vira configuração por contrato (régua, teste, vencimento). As propostas desta spec são ponto de partida validável, não constantes. |
| **Credencial de pagamento vazando** — chave do provedor Pix em código, log ou documento expõe a conta do vendedor. | Credenciais apenas no cofre de segredos, conta sandbox nesta fase, verificação automatizada de segredos no repositório (T0.5.2) e nenhum valor de chave em log ou na trilha. |
| **Decisão tomada "de cabeça"** e descoberta errada na Fase 3. | Campo de decisão final por item, checklist de aprovação abaixo e marco de saída bloqueando a Fase 1. |

## 11. Marco de saída da Fase 0

A Fase 0 só está concluída quando os três itens coexistem: **(1)** documento de decisões aprovado por Carlos, com os campos 0.1 a 0.5 preenchidos — **0.1 a 0.5 já estão preenchidos (10/12/2026)**; **(2)** migração V012 rodada em teste com o relatório de comparação zerado; **(3)** flag do módulo funcionando nos dois estados, provada pelos testes T0.7.2 e T0.7.3. **Sem esse marco, a Fase 1 não começa.**

### Checklist de aprovação

- [x] Decisão 0.1 — tabela da régua aprovada e registrada (opção B, 10/12/2026)
- [x] Decisão 0.2 — política pós-quitação registrada (opção A, 10/12/2026)
- [x] Decisão 0.3 — ampliação e troca de máquina registradas (A2 + B1, 10/12/2026)
- [x] Decisão 0.4 — devolução e primeira ativação registradas (B + D, teste sugerido de 7 dias, 10/12/2026)
- [x] Decisão 0.5 — provedor Pix escolhido: Mercado Pago (10/12/2026); conta de teste (sandbox) e credenciais no cofre são entrega da Fase 0
- [ ] Modelo de dados 0.6 revisado e aprovado
- [ ] Migração V012 aplicada em teste, comparação zerada
- [ ] Flag por vendedor provada ligada e desligada
- [ ] Testes T0.1 a T0.7 executados e registrados

### Próximos passos

1. Com as 5 decisões fechadas, cria-se a conta de teste (sandbox) do Mercado Pago e guardam-se as credenciais no cofre de segredos.
2. Executam-se 0.6 e 0.7 exatamente como especificado e roda-se a bateria de testes desta spec.
3. Cumprido o marco de saída, escreve-se a **Spec da Fase 1** — a próxima spec do projeto, no mesmo formato SDD: contexto, regras fechadas, critérios de aceite e testes antes de qualquer implementação.

*Documento: Spec da Fase 0 — Decisões e Fundação Técnica do Módulo Financeiro de Licenças (LicenseManager). Base: planejamento financeiro aprovado (PR #267) e cronograma de implementação validado (PR #268, merge f53c3da). Decisões 0.1 a 0.5 fechadas por Carlos em 10/12/2026: 0.1 a 0.4 como sugestões pré-selecionadas para o vendedor escolher no cadastro dele (dias de teste da 0.4: sugestão de 7 dias); 0.5 é a única decisão da plataforma — primeiro provedor Pix é o Mercado Pago. Cobrança pré-paga (modelo Netflix), confirmada em 10/12/2026.*
