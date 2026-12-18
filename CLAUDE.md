# Dispatch Engine

Motor de despacho de entregas em .NET, de código aberto. Acompanha o artigo
"Como o iFood encontra um entregador?", da newsletter Chronicles of a Pragmatic Programmer.

Autor: Rafael Miguel Filho (github.com/rafaelsmiguelsantos).

## Por que este projeto existe

Dois objetivos, nesta ordem:

1. **Vitrine técnica.** Mostrar, em C#, um motor que decide quem leva qual pedido com
   latência previsível e controle de alocação de memória.
2. **Aprendizado.** O autor quer entender cada decisão. Explique o porquê do que fizer,
   principalmente as escolhas de memória e de concorrência.

## Como trabalhar comigo

- Responda e explique em **português**.
- Siga os marcos na ordem (seção "Marcos"). Não pule para um marco adiante sem pedir.
- Rode build e testes ao fim de cada etapa e mostre o resultado.
- Antes de adicionar qualquer dependência, confirme que ela está mantida, é compatível com
  a versão do .NET em uso e tem licença compatível com MIT. Diga o que encontrou.
- Commits pequenos, um assunto por commit.
- Se uma decisão tiver mais de um caminho razoável, apresente as opções antes de escolher.

## O problema, em uma frase

Dados pedidos, entregadores e minutos de trajeto, decidir **quem leva qual pedido** de modo
que a comida pronta espere o mínimo possível.

O motor **não conhece ruas**. Ele pergunta "quantos minutos de A até B?" a um provedor e
decide com a resposta. Ruas, mapas e rotas ficam atrás dessa pergunta.

## Regras de domínio

- `departure = max(courierArrival, foodReady)`: o pedido sai quando a comida está pronta
  **e** alguém chegou. Vale o que vier por último.
- **Custo de uma ligação** entregador-pedido = minutos que a comida pronta espera a coleta.
  Se o entregador chega antes, o custo é zero.
- **Espera do entregador** na loja é um segundo indicador, medido à parte. Não entra no custo,
  mas aparece nas métricas (um custo zero pode esconder fila de motos na porta).
- **Guloso** = um pedido por vez, na ordem de chegada, para o entregador livre mais próximo.
  É a linha de base.
- **Matching** = todos os pedidos e entregadores da rodada decididos juntos, minimizando o
  custo total. Um entregador leva no máximo um pedido por rodada.
- **Rodada** = o motor não decide a cada pedido; junta o que está pendente e decide em
  intervalos curtos. Um pedido pode esperar rodadas enquanto ainda falta tempo de cozinha.
- **Oferta** = proposta enviada ao entregador. Tem identificador, validade e versão. Só vira
  atribuição com aceite dentro da validade. Recusa ou expiração devolve o pedido à próxima rodada.

## Teste de aceitação nº 1: o cenário do artigo

Às 20h00, dois entregadores livres, aceite imediato.

| Minutos de trajeto | Pizzaria | Hamburgueria |
|---|---|---|
| Ana | 2 | 3 |
| Bruno | 4 | 12 |

Pizza pronta às 20h06. Hambúrguer pronto às 20h03.

| Política | Atribuição | Comida esperando | Espera dos entregadores |
|---|---|---|---|
| Guloso (pizza primeiro) | Ana→pizza, Bruno→hambúrguer | 0 + 9 = **9 min** | 4 min |
| Matching | Bruno→pizza, Ana→hambúrguer | 0 + 0 = **0 min** | 2 min |

A pizza sai às 20h06 nas duas políticas.

**Variação:** com a pizza já pronta às 20h00, o matching ainda escolhe Bruno→pizza
(4 + 0 = 4 contra 2 + 9 = 11).

Esses números são fixos: vêm do artigo publicado. Se um teste discordar deles, o erro está no código.

## Arquitetura

Fluxo principal:

```
API de entrada → Ingestão → Índice espacial → Agendador de rodadas
   → Matriz de custo (consulta Tempo de trajeto) → Matching → Ofertas
   → PostgreSQL → Eventos (outbox) → Simulador
```

Recusa ou expiração em Ofertas devolve o pedido ao Agendador. Aceites entram pela API e vão
direto para Ofertas. Observabilidade e Qualidade atravessam tudo.

| Etapa | O que faz | Tecnologias | Técnicas |
|---|---|---|---|
| API de entrada | Recebe pedidos, posições e aceites | ASP.NET Core Minimal APIs, gRPC streaming, OpenAPI | Validação na borda, chave de idempotência, limite de taxa |
| Ingestão | Absorve o fluxo de posições | System.Threading.Channels, BackgroundService | Fila limitada com backpressure, escritor único, sequência por sessão + horário da medição, descarte de atualização antiga |
| Índice espacial | Responde "quem está perto desta loja?" | H3, struct-of-arrays | Célula da loja + vizinhas, validade da posição, leitura por snapshot |
| Agendador de rodadas | Dispara as rodadas | PeriodicTimer, TimeProvider | Rodadas de 1 a 2 s, segurar o pedido até perto de ficar pronto, orçamento de tempo por rodada |
| Tempo de trajeto | Responde "quantos minutos?" | `ITravelTimeProvider`, Haversine, OSRM opcional, Microsoft.Extensions.Resilience | Cache por par de células, timeout, circuit breaker, volta para linha reta se o provedor cair |
| Matriz de custo | Calcula o custo de cada par | `Span<T>`, `ArrayPool<T>`, `readonly struct` | Par inviável = custo infinito, buffer reaproveitado |
| Matching | Escolhe o melhor conjunto de pares | Algoritmo húngaro próprio | Matriz retangular (pode sobrar pedido ou entregador), guloso como linha de base |
| Ofertas | Ciclo de vida da proposta | Máquina de estados em `enum`, Npgsql, Dapper | Validade e versão, aceite por atualização condicional, aceite repetido devolve o mesmo resultado |
| PostgreSQL | Guarda o compromisso | Índice único parcial, migrations | Uma atribuição ativa por pedido e por entregador; atribuição e evento na mesma transação |
| Eventos | Publica o que foi decidido | Outbox no PostgreSQL, JSONL, Kafka opcional | Entrega ao menos uma vez, consumidores idempotentes, log só de acréscimo |
| Simulador | Compara políticas | Console .NET, semente fixa | Reexecução de cenário; primeiro reproduz o caso conhecido, depois testa a regra nova |
| Observabilidade | Mede o motor | OpenTelemetry, Prometheus, Grafana | Duração da rodada, comida esperando, espera do entregador, taxa de aceite, bytes alocados por rodada |
| Qualidade e entrega | Torna o repositório confiável | xUnit, FsCheck, Testcontainers, BenchmarkDotNet, GitHub Actions, Docker Compose | Teste de aceitação do artigo, testes de propriedade, CI |

Os nomes de biblioteca são o ponto de partida, não uma decisão fechada. Confirme cada um
antes de adotar (veja "Como trabalhar comigo").

## Persistência

Regra: **o que é efêmero fica em memória; o que é compromisso vai para banco relacional.**

- Posições dos entregadores: só em memória. Chegam o tempo todo e envelhecem em segundos.
- Matriz de custo e estado da rodada: só em memória, em buffers reaproveitados.
- Pedidos, ofertas e atribuições: PostgreSQL.
- Log de eventos: outbox no PostgreSQL; arquivo JSONL para o simulador.
- Sem banco não relacional: nenhum requisito aqui o justifica.

As portas de saída (seção "Arquitetura hexagonal") têm implementação em memória, que é o padrão. **O projeto precisa compilar, rodar e passar nos
testes sem nenhum banco instalado.** O adaptador PostgreSQL sobe com `docker compose`.

## Memória e desempenho

- Meta: **rodada de matching com 0 B alocados no heap** depois do aquecimento.
- Dados em arrays paralelos de `struct` (struct-of-arrays), não em listas de objetos.
- `Span<T>` e `ArrayPool<T>` para a matriz de custo; o mesmo buffer a cada rodada.
- Sem LINQ, closures, boxing ou `async` no caminho quente do matching.
- BenchmarkDotNet com `[MemoryDiagnoser]`: guloso × húngaro em 100×100 e 1.000×1.000.
  Resultados e o comando para repetir vão no README.
- Toda mudança no caminho quente roda o benchmark antes e depois.

## Fora do escopo

- Calcular rotas ou conhecer ruas. Um motor de rotas entra só como provedor de tempo de trajeto.
- Reproduzir o algoritmo de qualquer empresa. É um modelo didático, e o README precisa dizer isso.
- Dados reais de pessoas. Só dados sintéticos.
- Agrupar dois pedidos na mesma rota. Fica para depois do matching um-para-um.
- Várias instâncias do motor compartilhando estado.

## Arquitetura hexagonal (portas e adaptadores)

O domínio fica no centro e não sabe que existem HTTP, banco ou relógio do sistema.

```
src/Dispatch.Domain                regras puras: custo, guloso, húngaro, oferta (máquina de estados)
src/Dispatch.Application           casos de uso e portas: rodada, ingestão, aceite de oferta
src/Dispatch.Adapters.Api          entrada: Minimal APIs + gRPC
src/Dispatch.Adapters.Postgres     saída: IOfferStore, IEventLog (outbox)
src/Dispatch.Adapters.TravelTime   saída: ITravelTimeProvider (matriz, linha reta, OSRM)
src/Dispatch.Adapters.InMemory     saída: implementações em memória de todas as portas
src/Dispatch.Adapters.Telemetry    saída: OpenTelemetry
src/Dispatch.Host                  composição: injeção de dependência e hosted services
src/Dispatch.Simulator             entrada: console de simulação
tests/Dispatch.Domain.Tests
tests/Dispatch.Application.Tests
tests/Dispatch.Integration.Tests   Testcontainers
tests/Dispatch.Architecture.Tests  regra de dependência
tests/Dispatch.Memory.Tests        alocação e vazamento
benchmarks/Dispatch.Benchmarks
docs/                              maquete 3D (index.html), imagem e arquitetura
```

Regras:

- **Dependência aponta para dentro:** Adapters → Application → Domain. Nunca o contrário.
- `Dispatch.Domain` não referencia nenhum pacote além da biblioteca base do .NET.
- **Portas de entrada** (casos de uso) e **portas de saída** (`IPositionStore`, `IOfferStore`,
  `IEventLog`, `ITravelTimeProvider`, `TimeProvider`) são interfaces em `Application`.
- Adaptadores não se referenciam entre si. Só o `Host` conhece todos.
- Um **teste de arquitetura** falha o build se alguma dessas regras for quebrada.
- O caminho quente do matching vive no `Domain` e recebe `Span<T>`; nenhuma porta é chamada
  dentro do laço. A `Application` busca os dados antes e entrega os buffers prontos.

## Boas práticas e prevenção de vazamento de memória

Em .NET, vazamento quase sempre é referência esquecida ou recurso não liberado. Regras:

- **Buffers alugados:** todo `ArrayPool<T>.Rent` tem `Return` em `finally` (ou num tipo
  `IDisposable` próprio usado com `using`). Nunca guardar referência a um buffer devolvido.
- **Descartáveis:** `using` em tudo que é `IDisposable`/`IAsyncDisposable`. `PeriodicTimer`,
  `CancellationTokenSource` e registros de cancelamento são sempre descartados.
- **Coleções com limite:** canais sempre limitados; cache com tamanho máximo e expiração;
  o índice espacial **remove** entregadores cuja posição venceu. Nenhuma coleção cresce sem teto.
- **Sem estado estático mutável** e sem eventos estáticos. Quem assina um evento cancela a assinatura.
- **Sem closures capturando objetos grandes** em timers e tarefas de longa duração.
- **HTTP** sempre por `IHttpClientFactory`. **Conexões** de banco com `using`, devolvidas ao pool.
- **Serviços em segundo plano** param de forma limpa no desligamento e respeitam o token de cancelamento.
- **Arrays grandes** (acima de ~85 KB) vêm sempre do pool, para não fragmentar a memória.
- Analisadores do .NET ligados, com as regras de descarte de recursos tratadas como **erro**.
- Código simples primeiro: nomes claros, funções curtas, sem abstração que ainda não tem dois usos.

## Testes de memória (obrigatórios)

Ficam em `tests/Dispatch.Memory.Tests` e rodam no CI.

1. **Alocação zero no caminho quente:** mede os bytes alocados na thread antes e depois de N
   rodadas de matching já aquecidas e exige zero.
2. **Balanço do pool:** um `ArrayPool` de teste conta aluguéis e devoluções; ao fim de cada
   caso de uso os dois números têm de ser iguais, inclusive quando há exceção ou cancelamento.
3. **Teste de resistência:** dezenas de milhares de rodadas com entregadores entrando e saindo;
   a memória após coleta forçada não pode crescer além de uma margem pequena.
4. **Índice volta ao tamanho inicial:** depois que as posições vencem, a contagem de entradas
   retorna ao ponto de partida.
5. **Objetos liberados:** após descartar um serviço, uma referência fraca a ele deixa de estar
   viva depois da coleta.
6. **Fila limitada:** sob carga acima da capacidade, o canal nunca passa do limite configurado.
7. **Desligamento limpo:** parar o host descarta timers e tokens e não deixa tarefa pendurada.

O benchmark com medição de memória também roda no CI e falha se o matching passar a alocar.
Documente no README como investigar um vazamento com `dotnet-counters` e `dotnet-gcdump`.

## Convenções

- Código, identificadores, comentários e mensagens de commit em **inglês**.
  README e documentação em **português**.
- .NET na versão LTS mais recente instalada. C# com nullable habilitado e warnings como erro.
- Todo comportamento novo entra com teste, incluindo os de memória quando tocar em buffers,
  coleções ou serviços de longa duração. xUnit para unidade, FsCheck para propriedades
  (por exemplo: nenhum entregador recebe dois pedidos na mesma rodada; o custo do matching
  nunca é maior que o do guloso).
- Tempo sempre por `TimeProvider`, nunca `DateTime.Now`, para os testes serem determinísticos.

## Maquete 3D e documentação

- A maquete interativa do desenho de solução já existe como um único arquivo HTML.
  O autor vai colocá-la em `docs/index.html`, com a imagem em `docs/solution-design.png`.
  Não a reescreva; se ela ainda não estiver na pasta, peça os arquivos.
- O GitHub Pages serve a pasta `docs/`.
- O README mostra a imagem com link para a página da maquete.
- `docs/architecture.md`: uma página com o fluxo e a regra de persistência.

## O que o repositório precisa ter para ser um bom projeto aberto

- README que roda em 60 segundos: o problema em três linhas, um comando para subir e um
  `curl` que devolve o resultado do cenário do artigo.
- Seção "Fora do escopo" no README.
- Licença MIT.
- CI com build, testes e formatação a cada PR, com selo no README.
- Benchmark reproduzível, com os números no README.
- CONTRIBUTING, changelog e algumas issues marcadas como "good first issue".

## Marcos

Cada marco termina com testes passando e o README atualizado.

1. **Núcleo.** Solução e projetos na estrutura hexagonal; teste de arquitetura; custo; guloso;
   algoritmo húngaro; teste de aceitação nº 1 e a variação; testes de memória 1 e 2;
   primeiro benchmark; README inicial. Sem banco, sem API.
2. **Rodadas e candidatos.** Ingestão com Channels; índice H3; agendador; provedores de tempo
   de trajeto (matriz informada e linha reta); testes de memória 3, 4 e 6.
3. **Ofertas e persistência.** Máquina de estados; portas com implementação em memória;
   adaptador PostgreSQL; outbox; testes de integração.
4. **API.** Minimal APIs, gRPC para posições, OpenAPI, idempotência.
5. **Simulador e eventos.** Cenários com semente; comparação guloso × matching em escala.
6. **Observabilidade e entrega.** OpenTelemetry; Docker Compose; CI; `docs/`; CONTRIBUTING;
   testes de memória 5 e 7.

Comece pelo marco 1.
