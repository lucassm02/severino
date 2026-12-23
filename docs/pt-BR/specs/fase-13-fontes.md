# Fase 13: Fontes de Kubernetes e Docker

Refaz a importação da [Fase 4](fase-4-servicos.md). Antes ela tirava uma foto: olhava o contexto atual, importava e esquecia de onde veio. Agora a origem é uma **fonte**, que o Severino lembra e acompanha. Corresponde às etapas 3 e 4 da [análise de 2026-12](../analise-2026-12.md).

**Estado:** implementada; falta o [guia manual](../testes/fase-13-fontes.md).

## Fonte

`ServiceSource`, em `sources` no `config.json`. É identificada por tipo, lugar (Windows ou distro) e contexto do Kubernetes ou ID do Docker, a mesma chave de `ServiceOrigin`.

| Campo | Uso |
|---|---|
| `environment` | ambiente dos serviços importados e dos adicionados depois |
| `names` | formas de nome: `Short`, `Qualified`, `Full` |
| `newServices` | `Suggest` (padrão), `Add` ou `Ignore` |
| `known` | os serviços já vistos, como `loja/pedidos` |
| `dockerContext` | o contexto do Docker usado para chegar lá |

Quem já tinha serviços importados não perde nada: a fonte nasce na primeira consulta, e tudo o que existe nesse momento conta como já visto.

### Serviços novos

Um serviço é novo quando aparece pela primeira vez num namespace, ou projeto do Compose, de onde algo já foi importado. Precisa ter acesso e não estar parado. Containers sem projeto nunca são sugeridos: seriam quase sempre passageiros.

Com `Add`, só entram sozinhos os que respondem direto. Os que precisam de port-forward são sugeridos, porque cada um é um processo a mais rodando.

## Descoberta

- **Contexto explícito.** Todo `kubectl` leva `--context`. Trocar o contexto atual no terminal não muda nem quebra nada no Severino.
- **Teste de acesso.** Antes de oferecer uma porta direta, o Severino abre uma conexão TCP a partir do Windows, com limite de 2 s. Se há pod pronto e a porta não responde, o serviço vai por port-forward e a linha diz por quê. Sem pod pronto não há o que concluir. No Docker, vira só um aviso.
- **Docker por `docker inspect`.** Traz containers parados, o IP publicado, a saúde e a rede do host. Réplicas viram um serviço, que aponta para a primeira de pé. Containers de `docker compose run` ficam de fora. Num contexto remoto, o destino é a máquina do contexto.
- **Ingress.** Cada host tem seu destino; com TLS, a porta 443. O controlador vem do status do Ingress ou de um service conhecido (ingress-nginx, Traefik, HAProxy, Contour, Envoy, Kong), e vale o primeiro que responder. Erro de certificado do controlador não é ignorado sozinho.
- **HTTP é só sugestão.** Vem de `appProtocol`, do nome da porta ou dos números 80 e 8080. A marca só entra com a opção ligada na importação, porque passar pelo proxy muda o comportamento. O gRPC sem TLS vai direto ao destino mesmo numa porta marcada.

## Acompanhamento

O Kubernetes é seguido por `kubectl get services -A --watch-only`, com nova consulta a cada 5 minutos; o Docker, por `docker events`. Os dois só rodam com a distro de pé e a fonte respondendo.

Atualizar corrige portas e mantém as marcas de HTTP. Um serviço por port-forward continua por port-forward e ganha as portas novas. Um container parado fica com as portas que tinha.

## Tela

- **Importar:** contexto ao lado de cada ferramenta, namespaces que recolhem e marcam tudo, filtro de já importados, Ingress no fim da mesma lista e as opções num painel à direita. `kube-system` começa recolhido.
- **Aba Serviços:** cada fonte mostra quando foi conferida, o erro se houver, os serviços novos (Adicionar, Escolher, Dispensar) e, no menu, a regra para novos e a remoção dos não encontrados.

Marcar um namespace inteiro pega o que responde direto. Port-forwards só entram quando não há outro acesso ali.

## Fora desta fase

- Rotas por labels do Docker (`severino.host=`): segue em [ideias](../ideias.md).
- Gateway API do Kubernetes.
- Descobrir HTTP fazendo uma requisição ao serviço.
- Levar fontes em backups e arquivos de projeto: contexto e distro são da máquina.

## Conferido

Em 2026-12-23, contra um k3s v1.34 e o Docker 29 numa distro WSL: descoberta, port-forward respondendo 200, serviço novo sugerido em menos de 2 s nas duas fontes, container parado e removido diferenciados. Não foram conferidos com um ambiente real: contexto remoto do Docker, rede do host e controladores de Ingress que respondam do Windows.
