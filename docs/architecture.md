# Arquitetura

O motor responde a uma pergunta: **quem leva qual pedido**, para que a comida pronta espere o mínimo.
Ele não conhece ruas. Pergunta "quantos minutos de A até B?" a um provedor e decide com a resposta.

## O fluxo

```mermaid
flowchart LR
    api["API<br/>HTTP e gRPC"] --> ingestion["Ingestão<br/>fila limitada"]
    ingestion --> index["Índice espacial<br/>H3"]
    api --> orders["Pedidos pendentes"]
    orders --> scheduler["Agendador<br/>uma rodada por segundo"]
    index --> scheduler
    scheduler --> cost["Matriz de custo"]
    travel["Tempo de trajeto"] --> cost
    cost --> matching["Matching"]
    matching --> offers["Ofertas"]
    api -- "aceite ou recusa" --> offers
    offers -- "recusa ou expiração" --> orders
    offers --> store[("PostgreSQL<br/>ofertas e outbox")]
    store --> events["Eventos<br/>log ou JSONL"]
```

1. Posições entram por gRPC numa fila limitada. Se ela enche, quem envia espera.
2. Uma vez por segundo, o agendador junta os pedidos perto de ficar prontos e os entregadores por perto.
3. O matching escolhe os pares de menor custo total, olhando a rodada inteira.
4. Cada par vira uma oferta, com validade e versão. Só o aceite dentro do prazo vira compromisso.
5. Recusa ou expiração devolve o pedido à rodada seguinte, sem repetir aquele entregador por um tempo.

## Persistência

**O que é efêmero fica em memória; o que é compromisso vai para o banco.**

| Dado | Onde | Por quê |
|---|---|---|
| Posições | Memória | Chegam o tempo todo e envelhecem em segundos |
| Matriz e estado da rodada | Memória, em buffers reaproveitados | Só existem durante a decisão |
| Pedidos e ofertas | PostgreSQL | Alguém conta com eles: não podem sumir numa queda |
| Eventos | Outbox, na mesma transação da oferta | Ou os dois são gravados, ou nenhum |
| Minutos de trajeto vindos do OSRM | Memória, com teto e validade | Perguntar de novo custa pouco |

Sem banco configurado, uma implementação em memória ocupa o lugar do PostgreSQL. Quem garante uma só
atribuição ativa por pedido e por entregador é o banco, com índices únicos parciais. A memória do motor
só evita tentativas inúteis, sempre com prazo: se ela errar, o banco recusa.

Os eventos publicados saem do outbox após 7 dias. Pedidos e ofertas ficam: são o histórico.

## Queda do motor

Um segundo motor no mesmo banco espera a vez, parado numa trava do PostgreSQL. Quando o ativo cai, ele lê os
compromissos, espera 5 s para os celulares reconectarem e começa a decidir. Nunca há dois decidindo de
propósito; se acontecer por um instante, os índices únicos recusam a segunda oferta.

## Acesso

A identidade vem do token, nunca do corpo da chamada. Loja mexe nos seus pedidos; entregador, na sua posição
e nas suas ofertas. O motor não guarda senhas nem usuários: só confere a assinatura.

## Dependências

Adaptadores → aplicação → domínio. O domínio usa só a biblioteca base do .NET, e nenhuma porta é
chamada dentro do laço do matching. Só o `Host` conhece todos os adaptadores. O `Simulator` é uma segunda
composição, com os três que não precisam de servidor. Um teste falha se uma referência quebrar a regra.
