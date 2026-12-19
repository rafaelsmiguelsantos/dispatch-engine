# Como contribuir

Issues e pull requests são bem-vindos. Para mudanças grandes, abra uma issue antes.

## Preparar

Precisa do [SDK do .NET 11](https://dotnet.microsoft.com/download). Docker é opcional: sem ele, os testes
do PostgreSQL são pulados.

```
dotnet build Dispatch.slnx -c Release
dotnet test --solution Dispatch.slnx -c Release
dotnet format Dispatch.slnx
```

## Antes de abrir o pull request

- Todo comportamento novo tem teste.
- Código, comentários e commits em inglês; documentação em português.
- Commits pequenos, um assunto por commit.
- O domínio não ganha dependências. Um pacote novo em outro projeto precisa estar mantido e ter licença
  compatível com MIT.
- Tempo sempre por `TimeProvider`; nenhuma coleção cresce sem teto; tudo que é descartável é descartado.

Se mexer na rodada ou no matching, confira também que nada aloca (leva segundos):

```
dotnet run -c Release --project benchmarks/Dispatch.Benchmarks -- --check-allocation
```

E compare o tempo antes e depois com o benchmark completo, cujo comando está no
[README](README.md#memória-e-desempenho).

O CI roda formatação, build, testes, a verificação de alocação e o build da imagem.

## Boas primeiras contribuições

- Deixar o entregador desistir de uma entrega aceita, devolvendo o pedido à rodada.
- Um teste do provedor OSRM contra um servidor de verdade, com um mapa pequeno.
- Arquivar pedidos e ofertas antigos, que hoje só crescem.
- Uma opção do simulador para atrasar a cozinha: hoje a comida fica pronta sempre na hora prevista.
- Um cliente de demonstração que envie posições e pedidos sintéticos à API, para ver o painel se mexer.
