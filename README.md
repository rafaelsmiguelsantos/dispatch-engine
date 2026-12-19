# Dispatch Engine

[![CI](../../actions/workflows/ci.yml/badge.svg)](../../actions/workflows/ci.yml)

Dados pedidos, entregadores e minutos de trajeto, este motor decide **quem leva qual pedido**
para que a comida pronta espere o mínimo possível. Escrito em C# / .NET 11, com latência
previsível e **0 B alocados no heap** por rodada depois do aquecimento.

Acompanha o artigo "Como o iFood encontra um entregador?", da newsletter
*Chronicles of a Pragmatic Programmer*.

> **É um modelo didático.** Não reproduz o algoritmo do iFood nem de qualquer outra empresa, e
> usa apenas dados sintéticos.

[![Maquete 3D do motor, da API ao simulador](docs/solution-design.png)](https://claude.ai/artifact/SZGdrYfHS2vtECb9gfZ6fJ)

A [maquete interativa](https://claude.ai/artifact/SZGdrYfHS2vtECb9gfZ6fJ) mostra cada etapa e como uma entrega trabalho para a outra; há uma
cópia em [`docs/index.html`](docs/index.html). Ela é o desenho da solução, e algumas peças ficaram de fora do
código: Kafka e Dapper, trocado por Npgsql puro.

## Rode em 60 segundos

Precisa apenas do [SDK do .NET 11](https://dotnet.microsoft.com/download). Nenhum banco.

```
dotnet run -c Release --project src/Dispatch.Host
```

Em outro terminal, na raiz do repositório:

```
curl.exe -H "Content-Type: application/json" -d "@examples/article.json" http://localhost:5080/comparisons
```

(No Linux e no macOS, `curl`.) A resposta, formatada:

```json
[
  { "policy": "Greedy",
    "assignments": [{ "order": "pizza", "courier": "Ana" }, { "order": "hambúrguer", "courier": "Bruno" }],
    "foodWaitMinutes": 9, "courierWaitMinutes": 4 },
  { "policy": "Matching",
    "assignments": [{ "order": "pizza", "courier": "Bruno" }, { "order": "hambúrguer", "courier": "Ana" }],
    "foodWaitMinutes": 0, "courierWaitMinutes": 2 }
]
```

É o cenário do artigo: às 20h00, Ana está a 2 min da pizzaria e a 3 min da hamburgueria; Bruno,
a 4 e 12 min. A pizza fica pronta às 20h06 e o hambúrguer às 20h03. O guloso manda a mais
próxima para a pizza e deixa o hambúrguer esfriar. O matching olha os dois pedidos juntos.

Sem servidor, `dotnet run --project src/Dispatch.Simulator` mostra o mesmo no terminal.

Testes:

```
dotnet test --solution Dispatch.slnx -c Release
```

Use `-c Release`: em Debug o compilador gera a máquina de estados do `async` como classe, que
aloca, e os testes de alocação zero são pulados. Os testes de integração sobem um PostgreSQL
descartável no Docker; sem Docker são pulados, e com a variável `CI` definida falham.

### Tudo de uma vez, com Docker

```
docker compose up -d --wait --build
```

Sobe o motor, o PostgreSQL, o Prometheus e o Grafana, com o painel já pronto em
<http://localhost:3000>. O `curl` acima funciona do mesmo jeito. As portas só abrem em `localhost`.

### Só o PostgreSQL

Por padrão o motor guarda tudo em memória. Para usar o banco, suba-o e informe a conexão:

```
docker compose up -d --wait postgres
$env:ConnectionStrings__Dispatch = "Host=localhost;Username=dispatch;Password=dispatch;Database=dispatch"
dotnet run --project src/Dispatch.Host
```

(Em bash, `export ConnectionStrings__Dispatch="..."`.) As tabelas são criadas na subida.

### Ruas de verdade

Por padrão o trajeto é uma linha reta com fator de desvio. Com um servidor
[OSRM](https://github.com/Project-OSRM/osrm-backend) no ar, com o mapa da sua região, informe o endereço:

```
$env:Routing__Url = "http://localhost:5000"
```

O motor passa a considerar mão única, rio e ponte. Cada rodada parte da linha reta e troca pelo que as
rotas sabem. Se o OSRM demora mais de 500 ms ou cai, a rodada decide com a linha reta; depois de 3 falhas
seguidas, o motor espera 10 s antes de perguntar de novo. As respostas ficam guardadas por até 10 min, por
quadrados de cerca de 110 m. **Trânsito só entra se os dados do OSRM o tiverem**: o mapa puro não tem.

## A API

| Chamada | O que faz |
|---|---|
| `PUT /orders/{id}` | Envia um pedido |
| `DELETE /orders/{id}` | Cancela o pedido, mesmo com entregador a caminho. 409 se já foi entregue |
| `GET /couriers/{id}/offer` | O que o entregador tem para fazer: oferta a responder ou entrega aceita. 204 se nada |
| `GET /offers/{id}` | Como a oferta terminou, para quem respondeu e perdeu a conexão |
| `POST /offers/{id}/accept` e `/decline` | Responde à oferta |
| `POST /offers/{id}/complete` | Informa a entrega |
| `POST /comparisons` | Compara guloso e matching sobre tempos informados. Não mexe em nada real |
| gRPC `Positions.Report` | Fluxo de posições, uma conexão longa por entregador |

HTTP na porta 5080 e gRPC na 5081: sem TLS, os dois protocolos não dividem a mesma porta. O contrato
HTTP está em `/openapi/v1.json` e o gRPC em
[`positions.proto`](src/Dispatch.Adapters.Api/Protos/positions.proto).

- **Repetir é seguro.** O id do pedido é a chave de idempotência: 201 na primeira vez, 200 na
  repetição, 409 se o id já pertence a outro pedido ou foi cancelado. Aceite, recusa, entrega e cancelamento
  repetidos devolvem o mesmo resultado. Se o banco estiver fora, a resposta é 503: basta repetir.
- **Validação na borda.** Coordenada impossível, campo ausente ou horário a mais de 24 h viram 400,
  com o motivo. Nada inválido chega ao motor.
- **Limite de taxa.** 50 chamadas por segundo por endereço, com folga para rajadas de 100. Acima
  disso, 429 com `Retry-After`. Atrás de um proxy, todos contam como um endereço só.
- **Posições não têm esse limite.** Se o motor atrasa, ele para de ler, e o HTTP/2 faz quem envia
  esperar. A memória não cresce.

### Quem pode o quê

Toda chamada precisa de um token JWT, menos `/comparisons`, `/health` e o contrato OpenAPI. A identidade
vem sempre do token, nunca do corpo da chamada:

| `role` | `sub` | Pode |
|---|---|---|
| `store` | nome da loja | Enviar pedidos e cancelar os **seus** |
| `courier` | número do entregador | Enviar a **sua** posição, ver e responder as **suas** ofertas |

Para desenvolver, a ferramenta do .NET emite tokens com uma chave local, guardada fora do repositório:

```
dotnet user-jwts create --project src/Dispatch.Host --role store --name pizzaria
dotnet user-jwts create --project src/Dispatch.Host --role courier --name 1
```

Envie em `Authorization: Bearer <token>`; no gRPC, no metadado de mesmo nome. Para os tokens valerem no
Docker Compose, veja a chave com `dotnet user-jwts key --project src/Dispatch.Host` e ponha o valor na
variável `Authentication__Schemes__Bearer__SigningKeys__0__Value` antes de subir.

Em produção, aponte para o seu provedor de identidade: `Authentication__Schemes__Bearer__Authority` e
`Authentication__Schemes__Bearer__ValidAudiences__0`. Sem nada configurado, nenhum token vale: esquecer
fecha a API, não abre.

> **O motor fala sem criptografia.** Fora da sua máquina, ponha um proxy com TLS na frente; sem isso, um
> token pode ser copiado no caminho. Um token vale até vencer, então prefira os de vida curta.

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
   não chegar em 800 ms, a rodada é abandonada e a próxima tenta de novo. O OSRM nunca chega a isso:
   desiste em 500 ms e cede lugar à linha reta.
6. O **matching** decide. Cada par vira uma **oferta**, e o pedido e o entregador saem das próximas
   rodadas enquanto ela estiver de pé.

Há três provedores de trajeto: matriz informada, linha reta (Haversine × fator de desvio) e OSRM.

## O ciclo de uma oferta

```
Pendente ── aceite ──> Aceita ── entrega ──> Concluída
   ├────── recusa ───> Recusada │                 ↑ aviso atrasado
   ├────── 30 s ─────> Expirada └──── 2 h ───> Não confirmada
   └── cancelamento ─> Cancelada   (vale também para a aceita)
```

- **Oferta aceita é a atribuição.** Não há uma segunda tabela para manter em acordo com a primeira.
- **Aceite repetido devolve o mesmo resultado**, mesmo depois do prazo ou da entrega. O celular pode
  tentar de novo sem medo.
- **Recusa ou expiração** devolve o pedido à próxima rodada, no mesmo lugar da fila. O mesmo
  entregador só volta a ser consultado sobre aquele pedido após 2 min; sem isso, o matching
  escolheria a mesma pessoa para sempre.
- **Entrega sem notícia** vira "não confirmada" após 2 h (`Offers__MaxDelivery`): o entregador fica livre e
  sai um evento. O pedido **não** é ofertado de novo, porque a comida pode ter chegado.
- **Cancelar** libera o entregador na hora. Ele descobre ao consultar o que tem para fazer.

### Duas garantias

**Ninguém recebe dois.** Índices únicos parciais no PostgreSQL permitem uma oferta viva por pedido e
uma por entregador. Vale mesmo que o código erre. O aceite é uma atualização condicional: só grava
se a versão ainda é a que foi lida. Se aceite e expiração chegam juntos, um vence e o outro lê o
resultado.

**Nenhum evento se perde.** A mudança e o evento vão na mesma instrução SQL (*outbox*). Um processo
à parte publica e só depois marca como publicado. Se cair no meio, o evento sai de novo: quem
consome deve ignorar repetidos pelo par oferta e versão. A publicação vai para o log ou, com
`Events__File` definido, para um arquivo JSONL: um evento por linha, só de acréscimo.

**O disco não enche de eventos.** Os já publicados saem da tabela `outbox` após 7 dias (`Events__Retention`),
em lotes pequenos. O arquivo é trocado ao chegar a 100 MB, e ficam os 10 últimos (`Events__MaxFileBytes` e
`Events__MaxFiles`). Um evento ainda não publicado nunca é apagado.

### Banco e memória

O banco guarda a verdade. A memória guarda só **reservas com prazo**. Se a conexão cair entre gravar
e responder, a reserva vence sozinha e o pedido volta; se a memória estiver atrasada, o banco recusa
a oferta. Ao reiniciar, o motor lê do banco os pedidos abertos e as ofertas vivas.

Sem banco, pedidos e ofertas se perdem quando o processo para, e o motor avisa isso no log ao subir.

### Instância reserva

Dois motores no mesmo PostgreSQL não dividem o trabalho: um decide, o outro espera. Para ver:

```
docker compose --profile standby up -d --wait --build
docker compose kill engine
```

O segundo, na porta 5090, assume em cerca de um segundo.

- **Quem decide segura uma trava** (*advisory lock*) numa conexão própria. Se o processo morre, a conexão cai
  e o PostgreSQL passa a trava. Se a máquina some da rede, o banco encerra a sessão em 10 s. Não há prazo
  medido por relógio, então hora errada não causa dois donos.
- **Quem espera nem abre as portas.** Um balanceador acha o motor ativo só de tentar conectar.
- **Posições não são copiadas.** Elas envelhecem em segundos e os celulares reenviam ao reconectar. Por isso
  a primeira rodada espera 5 s: decidir com os dois primeiros a voltar daria a eles os pedidos da cidade toda.
- **A trava poupa trabalho; quem protege os dados é o índice único.** Se por um instante dois motores acharem
  que é sua vez, o banco recusa a segunda oferta. O que perdeu a vez para, com código de erro, e quem o
  supervisiona o sobe de novo como reserva.

### O relógio

Prazos e idade das posições são diferenças de tempo. Se a hora do sistema saltar 30 s, todas as ofertas
venceriam juntas. Por isso o motor anda com o contador da máquina, que só avança, e corrige a diferença aos
poucos (no máximo 5%). Acima de 1 s de diferença, ele avisa no log e em `dispatch.clock.drift`.

O celular pode estar com a hora errada: se enviar também `sent_at`, o motor usa só a idade da leitura, e o
erro dele se cancela.

### Limitações conhecidas

- O entregador não consegue desistir depois de aceitar. Só a loja cancela, e aí o pedido acaba.
- O PostgreSQL é um ponto único de falha. Com ele fora, nada novo é aceito até ele voltar.
- As tabelas de pedidos e ofertas guardam todo o histórico e só crescem.
- Um celular com a hora errada que não envie `sent_at` tem as posições descartadas. Elas aparecem no painel
  como `outside_validity`.
- O servidor de mapas é por sua conta. Os testes usam um OSRM falso; contra um de verdade, só o formato da
  pergunta e da resposta foi conferido.

## O matching compensa?

O simulador põe uma cidade sintética em volta do **motor real**: as mesmas rodadas, ofertas e outbox.
Só o relógio, as posições e as respostas são inventados. As duas políticas enfrentam os mesmos
pedidos, e cada entregador responde igual ao mesmo pedido nas duas.

```
dotnet run -c Release --project src/Dispatch.Simulator -- compare
```

300 entregadores, 60 lojas, 1 h de pedidos, 10 noites por carga. Tempos em minutos:

| Pedidos/h | Política | Comida esperando (média) | p95 | Espera do entregador | Noites melhores |
|---:|---|---:|---:|---:|---:|
| 800 | Guloso | 0,01 | 0,0 | 5,12 | 9 de 10 |
| 800 | Matching | 0,03 | 0,1 | 0,93 | 1 de 10 |
| 1.200 | Guloso | 4,15 | 17,9 | 2,40 | 0 de 10 |
| 1.200 | Matching | 0,69 | 4,8 | 1,29 | 10 de 10 |
| 1.600 | Guloso | 18,08 | 44,2 | 1,12 | 0 de 10 |
| 1.600 | Matching | 0,89 | 4,2 | 0,75 | 10 de 10 |

- **Sobra gente (800/h): empate na comida.** O guloso até ganha por cerca de um segundo. O ganho do
  matching está no entregador, que espera muito menos na loja.
- **Falta gente (1.600/h): o matching ganha por muito.** Mandar gente cedo demais explica só uma parte:
  sem antecedência nenhuma (`--hold-minutes 0`), o guloso ainda espera 12,1, contra 5,0 do matching.
- **No meio (1.200/h), parte da diferença é do ajuste, não do algoritmo.** Com os 8 min de
  antecedência padrão, o guloso manda gente cedo demais. Com 6 min (`--hold-minutes 6`), ele cai para
  0,56, contra 0,51 do matching: quase empate. A 1.600/h, o melhor guloso entre 0 e 12 min de
  antecedência ainda espera 10,8, contra 0,8 do melhor matching.

É um modelo: velocidade constante, tempo de cozinha sempre certo, ninguém entra nem sai do turno. Os
números comparam políticas entre si; não preveem uma operação real.

### Gravar e repetir

```
dotnet run -c Release --project src/Dispatch.Simulator -- record noite
dotnet run -c Release --project src/Dispatch.Simulator -- replay noite
```

`record` guarda o cenário e os eventos na pasta. `replay` roda de novo, confere evento por evento e só
então testa a outra política no mesmo cenário. Se uma mudança no motor alterar a decisão, ele aponta o
primeiro evento diferente.

## Arquitetura

Hexagonal: adaptadores → aplicação → domínio. Um teste falha se uma referência apontar para fora. O fluxo
e a regra de persistência, em uma página: [docs/architecture.md](docs/architecture.md).

| Projeto | Papel | Estado |
|---|---|---|
| `Dispatch.Domain` | Custo, guloso, húngaro, estados da oferta. Só a biblioteca base do .NET | pronto |
| `Dispatch.Application` | Rodada, agendador, ingestão, ofertas, outbox e portas | pronto |
| `Dispatch.Adapters.InMemory` | Índice espacial em H3; ofertas e outbox em memória | pronto |
| `Dispatch.Adapters.Postgres` | Pedidos, ofertas, outbox, migrações e trava da reserva | pronto |
| `Dispatch.Adapters.TravelTime` | Matriz informada, linha reta e OSRM com cache | pronto |
| `Dispatch.Host` | Composição e serviços em segundo plano | pronto |
| `Dispatch.Adapters.JsonLines` | Eventos em arquivo: escrita e leitura | pronto |
| `Dispatch.Simulator` | Cenário do artigo, comparação, gravação e reexecução | pronto |
| `Dispatch.Adapters.Api` | HTTP, gRPC, autenticação, validação e limite de taxa | pronto |
| `Dispatch.Adapters.Telemetry` | Métricas com OpenTelemetry | pronto |

## Observabilidade

O motor mede por OpenTelemetry e só envia se `OTEL_EXPORTER_OTLP_ENDPOINT` estiver definido, como faz o
`compose.yaml`. O Prometheus recebe direto, sem coletor no meio.

![Painel do Grafana com uma carga sintética](docs/dashboard.png)

| Métrica | O que diz |
|---|---|
| `dispatch.round.duration`, `dispatch.decision.duration` | Duração da rodada inteira e só da decisão |
| `dispatch.decision.allocated`, `dispatch.decision.measured` | Bytes alocados e rodadas medidas. A divisão dá bytes por rodada |
| `dispatch.pairs.food_wait`, `dispatch.pairs.courier_wait`, `dispatch.pairs` | Espera **prevista** da comida e do entregador, e pares escolhidos |
| `dispatch.offers` | Ofertas por estado. Daí sai a taxa de aceite |
| `dispatch.positions` | Posições por resultado: aceitas, velhas, fora da validade |
| `dispatch.orders.pending`, `dispatch.couriers.located`, `dispatch.positions.queued` | O que o motor tem agora |
| `dispatch.round.failures` | Rodadas abandonadas |
| `dispatch.travel_times` | Pares medidos por rota (`routed`) ou por linha reta (`estimated`) |
| `dispatch.routing.failures` | Rodadas em que o OSRM falhou ou demorou demais |
| `dispatch.clock.drift` | Quanto a hora do sistema se afastou da do motor |

Um tamanho novo de rodada aloca o buffer uma vez, e o pool o guarda. Por isso a linha de bytes alocados
tem picos no começo e depois fica em zero.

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
| Achar recusas recentes (lista cheia, 2.000) | 0,34 ms | 0 B |
| Tempos de trajeto em linha reta | 11,2 ms | 0 B |
| Tempos de trajeto + matching | 14,0 ms | 0 B |

AMD Ryzen 7 5800H, Windows 11, .NET 11.0.1. O húngaro inclui montar a matriz de custo. O tempo
depende dos dados: com muitos custos zero, a busca acaba cedo. No pior caso teórico ela cresce
com o cubo do tamanho. Para repetir:

```
dotnet run -c Release --project benchmarks/Dispatch.Benchmarks -- --filter "*" --inProcess --warmupCount 5 --iterationCount 10
```

Para conferir só a alocação, em segundos (o CI faz o mesmo e falha se algo alocar):

```
dotnet run -c Release --project benchmarks/Dispatch.Benchmarks -- --check-allocation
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
  realmente espera (uma chamada de rede), essa espera aloca, fora do caminho quente. Com o OSRM, só
  a primeira pergunta sobre cada par espera: o que está no cache responde na hora, com 0 B.
- **Cache em duas gerações.** Quando a atual enche ou envelhece, vira a anterior, e o dicionário que era
  a anterior é esvaziado e reutilizado. O tamanho tem teto e nenhuma entrada precisa de data própria.

- **Índice em arrays paralelos.** Cada entregador ocupa uma posição fixa, e os de uma mesma célula
  formam uma lista ligada de inteiros. Mover alguém não cria objetos no índice.
- **Nada cresce sem teto.** Fila, pedidos pendentes, índice e cache de vizinhança têm limite.

Fora do matching, a rodada aloca um pouco: os tokens do orçamento de tempo, as ofertas e a gravação.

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

- Calcular rotas: o motor só pergunta "quantos minutos de A até B?". Quem conhece as ruas é o OSRM.
- Reproduzir o algoritmo de qualquer empresa.
- Dados reais de pessoas.
- Agrupar dois pedidos na mesma rota.
- Várias instâncias decidindo ao mesmo tempo. A reserva só espera a vez.

## Como contribuir

Veja o [CONTRIBUTING](CONTRIBUTING.md), com ideias para uma primeira contribuição, e o
[changelog](CHANGELOG.md).

## Licença

[MIT](LICENSE)
