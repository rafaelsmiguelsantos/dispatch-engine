# Changelog

Formato do [Keep a Changelog](https://keepachangelog.com/pt-BR/1.1.0/).

## [Não lançado]

### Adicionado

- Matching pelo algoritmo húngaro, com prioridade por atraso, e guloso como linha de base.
- Rodadas periódicas, índice espacial em H3 e fila limitada de posições.
- Ofertas com validade e versão, em memória ou PostgreSQL, com eventos por outbox.
- API HTTP e gRPC, com OpenAPI, idempotência e limite de taxa.
- Simulador com semente: compara políticas, grava e reexecuta.
- Eventos em arquivo JSONL.
- Métricas por OpenTelemetry e painel do Grafana.
- Docker Compose com o motor, PostgreSQL, Prometheus e Grafana.
- CI com testes e verificação de alocação zero.
- Maquete 3D interativa do desenho da solução.
- Autenticação por JWT, com papéis de loja e de entregador.
- Cancelamento de pedido, e consulta de uma oferta depois de uma conexão perdida.
- Entrega sem notícia vira "não confirmada" e libera o entregador.
- Tempo de trajeto por ruas com OSRM, com cache, limite de tempo e volta à linha reta.
- Instância reserva, que assume quando a ativa cai.
- Relógio que não salta com a hora do sistema, e `sent_at` nas posições.
- Limpeza do outbox e rotação do arquivo de eventos.

### Mudado

- As respostas a ofertas não levam mais `courierId`: quem responde é o dono do token.
