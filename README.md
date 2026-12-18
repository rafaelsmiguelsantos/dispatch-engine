# Dispatch Engine

Dados pedidos, entregadores e minutos de trajeto, este motor decide **quem leva qual pedido**
para que a comida pronta espere o mínimo possível. Escrito em C# / .NET 11, com latência
previsível e **0 B alocados no heap** por rodada depois do aquecimento.

Acompanha o artigo "Como o iFood encontra um entregador?", da newsletter
*Chronicles of a Pragmatic Programmer*.

> **É um modelo didático.** Não reproduz o algoritmo do iFood nem de qualquer outra empresa, e
> usa apenas dados sintéticos.

## Rode em 60 segundos

Precisa apenas do [SDK do .NET 11](https://dotnet.microsoft.com/download). Nenhum banco.

```
dotnet run --project src/Dispatch.Simulator
```

```
Greedy   | Ana -> pizza, Bruno -> hambúrguer    | comida esperando: 9 min | espera dos entregadores: 4 min
Matching | Bruno -> pizza, Ana -> hambúrguer    | comida esperando: 0 min | espera dos entregadores: 2 min
```

É o cenário do artigo: às 20h00, Ana está a 2 min da pizzaria e a 3 min da hamburgueria; Bruno,
a 4 e 12 min. A pizza fica pronta às 20h06 e o hambúrguer às 20h03. O guloso manda a mais
próxima para a pizza e deixa o hambúrguer esfriar. O matching olha os dois pedidos juntos.

Testes:

```
dotnet test --solution Dispatch.slnx -c Release
```

Use `-c Release`: em Debug o compilador gera a máquina de estados do `async` como classe, que
aloca, e os testes de alocação zero são pulados.

## Como decide

- O pedido sai quando a comida está pronta **e** alguém chegou: vale o que vier por último.
- **Custo** de um par = tempo que a comida pronta espera a coleta.
- **Espera do entregador** é medida à parte. Não entra no custo.
- **Guloso** (linha de base): um pedido por vez, na ordem de chegada, para o livre mais próximo.
- **Matching**: algoritmo húngaro próprio. Primeiro atende o maior número possível de pedidos;
  entre essas soluções, escolhe a de menor custo total.
- **Prioridade por atraso**: quando faltam entregadores, quem fica de fora é decidido também pelo
  atraso. Sem isso, um pedido pronto poderia perder a vez para sempre para pedidos ainda na
  cozinha, que custam zero.

A prioridade soma a cada pedido um valor igual para todos os entregadores: 2 × a diferença entre a
hora em que ele fica pronto e a do pedido mais atrasado da rodada. Por ser igual na linha toda, ela
não muda a escolha quando todos os pedidos são atendidos. O peso é 2 porque 1 apenas anularia a
espera que já está no custo. Na falta de entregadores, o custo da rodada pode ficar maior do que
sem a prioridade, e até maior que o do guloso: é o preço de não abandonar ninguém.

## Como uma rodada acontece

1. **Posições** entram por uma fila limitada. Cheia, ela faz quem envia esperar. Um único
   consumidor aplica as leituras e descarta as antigas (sequência dentro da sessão; horário da
   medição entre sessões).
2. O **índice H3** guarda a última posição de cada entregador e remove quem está em silêncio há
   mais de 30 s.
3. A cada **1 s**, o agendador remove os vencidos e separa os pedidos que ficam prontos em até
   8 min. Os demais esperam.
4. Para esses pedidos, o índice devolve os entregadores livres na célula da loja e nos 3 anéis
   vizinhos. Se não couber todo mundo, cada loja tem uma cota mínima.
5. O **provedor de trajeto** responde os minutos. Acima de 30 min, o par é inviável. Se a resposta
   não chegar em 800 ms, a rodada é abandonada e a próxima tenta de novo.
6. O **matching** decide. Os pedidos decididos saem da fila e os entregadores ficam reservados.

Há dois provedores de trajeto: matriz informada e linha reta (Haversine × fator de desvio).

### Limitação conhecida

A reserva de um entregador ainda não é desfeita por recusa ou entrega concluída. Isso chega com as
ofertas, no próximo marco.

## Arquitetura

Hexagonal: adaptadores → aplicação → domínio. Um teste falha se uma referência apontar para fora.

| Projeto | Papel | Estado |
|---|---|---|
| `Dispatch.Domain` | Custo, guloso, húngaro. Só a biblioteca base do .NET | pronto |
| `Dispatch.Application` | Rodada, agendador, ingestão, pedidos pendentes e portas | pronto até o marco 2 |
| `Dispatch.Adapters.InMemory` | Índice espacial de posições em H3 | pronto |
| `Dispatch.Adapters.TravelTime` | Matriz informada e linha reta | pronto |
| `Dispatch.Host` | Composição e serviços em segundo plano | sobe, mas ainda sem entrada de dados |
| `Dispatch.Simulator` | Console | cenário do artigo |
| `Dispatch.Adapters.Api`, `.Postgres`, `.Telemetry` | API, persistência, métricas | só o esqueleto |

## Memória e desempenho

| Cenário | 100×100 | 1.000×1.000 | Alocado |
|---|---:|---:|---:|
| Guloso | 5,9 µs | 0,72 ms | 0 B |
| Húngaro, prontidão variada | 53 µs | 6,3 ms | 0 B |
| Húngaro, toda a comida já pronta | 301 µs | 55 ms | 0 B |

Uma rodada inteira no teto padrão (500 pedidos, 1.000 candidatos tirados de 10.000 entregadores):

| Etapa | Tempo | Alocado |
|---|---:|---:|
| Achar candidatos no índice | 18 µs | 0 B |
| Tempos de trajeto em linha reta | 11,2 ms | 0 B |
| Tempos de trajeto + matching | 13,1 ms | 0 B |

AMD Ryzen 7 5800H, Windows 11, .NET 11.0.1. O húngaro inclui montar a matriz de custo. O tempo
depende dos dados: com muitos custos zero, a busca acaba cedo. No pior caso teórico ela cresce
com o cubo do tamanho. Para repetir:

```
dotnet run -c Release --project benchmarks/Dispatch.Benchmarks -- --filter "*" --inProcess --warmupCount 5 --iterationCount 10
```

Escolhas que levam a 0 B:

- **Quem chama é dono dos buffers.** O domínio recebe `Span<T>` e nunca aluga nem cria arrays.
- **Um aluguel por tipo.** A rodada aluga um `int[]` e um `long[]` do `ArrayPool`, fatia e
  devolve em `finally`.
- **Pool dedicado, não o `Shared`.** O `ArrayPool.Shared` pode descartar arrays ociosos quando há
  uma coleta completa, e a rodada seguinte alocaria megabytes de novo. O pool do `Host` guarda o seu.
- **Segundos inteiros, não `double`.** Somas exatas, sem tolerância de comparação, e metade do
  tamanho na matriz.
- **`ValueTask`.** Se o provedor de trajeto responde na hora, o `async` não aloca. Se ele
  realmente espera (uma chamada de rede), essa espera aloca, fora do caminho quente.

- **Índice em arrays paralelos.** Cada entregador ocupa uma posição fixa, e os de uma mesma célula
  formam uma lista ligada de inteiros. Mover alguém não cria objetos no índice.
- **Nada cresce sem teto.** Fila, pedidos pendentes, índice e cache de vizinhança têm limite.

O agendador em si aloca um pouco por rodada (os tokens do orçamento de tempo), fora do matching.

### Investigando um vazamento

```
dotnet tool install --global dotnet-counters
dotnet tool install --global dotnet-gcdump
dotnet-counters monitor --process-id <PID> --counters System.Runtime
dotnet-gcdump collect --process-id <PID>
```

1. Em `dotnet-counters`, observe o heap **depois** das coletas. Oscilar é normal; um piso que só
   sobe indica vazamento.
2. Colete dois `gcdump` com alguns minutos de carga entre eles.
3. Abra os dois no Visual Studio ou no PerfView, compare as contagens por tipo e siga a cadeia de
   referências do tipo que cresceu até a raiz que o segura.

## Fora do escopo

- Calcular rotas ou conhecer ruas: o motor só pergunta "quantos minutos de A até B?".
- Reproduzir o algoritmo de qualquer empresa.
- Dados reais de pessoas.
- Agrupar dois pedidos na mesma rota.
- Várias instâncias compartilhando estado.

## Licença

[MIT](LICENSE)
