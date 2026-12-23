# Análise: protocolos e uso diário

**Data:** 2026-12-23. **Status:** etapas 1 e 3 implementadas em 2026-12-23; o resto é proposta. Continua a [análise do Severino 0.7.1](analise-2026-12.md). O que for aprovado ganha spec em [specs/](specs/).

As tabelas descrevem o que foi encontrado **antes** das correções. O estado atual está em [O que já foi corrigido](#o-que-já-foi-corrigido).

- **Medido:** testado com o proxy real do Severino na frente de um RabbitMQ 4.4.2 em container, no WSL espelhado.
- **Código:** concluído pela leitura do código, sem reproduzir com o app aberto.

## O caso do RabbitMQ

**O Severino altera o caminho da URL.** O vhost padrão do RabbitMQ se chama `/`, e o dashboard o escreve como `%2F`. O proxy codifica o `%` de novo, e o RabbitMQ recebe `%252F`, um vhost que não existe.

| Chamada do dashboard | Direto | Por rota do Severino |
|---|---|---|
| Página inicial e visão geral | 200 | 200 |
| Abrir, criar ou esvaziar uma fila | 200, 201, 204 | 404 |
| Abrir uma exchange, publicar ou ler mensagem | 200 | 404 |
| Permissões do vhost | 200 | 404 |
| Ligações (bindings) da fila | 1 item | **200 com lista vazia** |

**Por que a causa não aparecia:**

- Requisições mostra o caminho que o navegador mandou (`%2F`), e não o que saiu para o destino (`%252F`).
- O 404 vem do RabbitMQ, sem nada que aponte para o Severino.
- A saúde fica verde, porque só confere se a porta abre.

**Correção:** repassar o caminho como o cliente o escreveu. Um protótipo fora do projeto respondeu igual ao acesso direto nas 9 chamadas testadas. Trechos como `/../` devem continuar resolvidos antes do repasse, para ninguém contornar a senha de uma rota com caminho.

**Alcance:** qualquer app com `%2F` no caminho, como GitLab e registros de pacotes. O proxy também troca `%2B` por `+` e `%3A` por `:`, o que pode invalidar URLs assinadas, como as do S3 (não testado).

**Na versão 0.7.1:** cadastrar o dashboard como serviço, com a porta 15672 sem a marca HTTP.

## O que passa e o que não passa

| Protocolo | Por rota | Por serviço (túnel) | Por serviço (porta HTTP) |
|---|---|---|---|
| HTTP com `%2F` no caminho | **quebra** | funciona | **quebra** |
| WebSocket | funciona, também em HTTPS e HTTP/2 (MQTT e STOMP) | funciona | funciona |
| SSE | funciona, evento a evento | funciona | funciona |
| AMQP 5672 e MQTT 1883 | não se aplica | funciona | não se aplica |
| gRPC sem TLS no destino | **quebra** | funciona | **quebra** |
| UDP | não existe | não existe | não existe |

## Outros problemas de conexão

| # | Problema | Efeito | Origem |
|---|---|---|---|
| 1 | Conexão parada por 10 minutos numa rota é encerrada | WebSocket e SSE sem tráfego caíram aos 10 min 00 s, sem aviso de encerramento. Requisições não diz que foi o Severino. Apps que mandam sinais de vida não são afetados | medido |
| 2 | Porta já aberta por um container do WSL espelhado | O Severino não consegue abrir a porta e avisa, mas o nome responde mesmo assim, direto no container. HTTPS, regras e Requisições ficam de fora sem que a tela diga isso | medido |
| 3 | A página 502 diz "Destino fora do ar" também quando o destino responde em outro protocolo | Uma rota para a porta AMQP parece um RabbitMQ parado | medido |
| 4 | Senha Basic na rota de um app que também usa Basic | Os dois disputam o mesmo cabeçalho e não dá para entrar. O dashboard do RabbitMQ é um caso | medido |
| 5 | A lista de portas que não são HTTP tem 12 entradas | Faltam 1883, 5671, 8883 e 61613, entre outras. O aviso só aparece ao criar a rota, não ao editar | código |
| 6 | Saúde é só "a porta abriu" | Um app que responde 500 em tudo aparece verde | código |

## Uso diário

| # | Falta | Efeito | Tamanho |
|---|---|---|---|
| 1 | Busca e filtro por status ou método em Requisições; hoje só há filtro por domínio | Achar um erro entre 1.000 linhas é rolar a lista | pequeno |
| 2 | Serviços no filtro de Requisições. O filtro de uma rota curinga existe, mas não casa com nada | Não dá para isolar um serviço | pequeno |
| 3 | "Ver requisições" no menu da rota e do serviço | É preciso trocar de aba e filtrar de novo | pequeno |
| 4 | Testar um endereço: nome, porta, certificado, proxy e destino, passo a passo | Quando algo falha, a pessoa descobre sozinha em qual parte | médio |
| 5 | Recolher grupos, reordenar e agir sobre vários itens | Com muitos serviços importados, a lista fica longa | médio |
| 6 | Atalhos de teclado (Ctrl+N, Ctrl+F, trocar de aba) | Tudo depende do mouse | pequeno |
| 7 | A janela não lembra tamanho nem posição | Abre sempre em 880×560, pequena para Requisições com detalhes | pequeno |
| 8 | Configurações é uma página única e longa | Projetos e backup ficam no fim | pequeno |
| 9 | Restaurar uma versão anterior | Há 5 cópias automáticas, sem tela para voltar, e cada mudança empurra a mais antiga | pequeno |
| 10 | Criar serviços e ler Requisições pelo PowerShell | Hoje o módulo só lista serviços | médio |

Tudo nesta tabela vem do código. Do lado do DNS, seguem pendentes o cadastro em lote, a explicação de para onde um nome vai e os grupos (etapa 5 da análise anterior).

## Ordem proposta

1. **Repasse fiel:** o caminho sem alteração, Requisições mostrando o que saiu para o destino, e a 502 separando "fora do ar" de "não fala HTTP".
2. **Requisições úteis:** itens 1 a 3 do uso diário.
3. **Conexões:** gRPC sem TLS, conexões paradas, o aviso da porta ocupada pelo WSL e a disputa do Basic.
4. **Testar um endereço**, que também atende à parte do DNS.
5. **Conforto:** itens 5 a 10.

UDP fica de fora até aparecer um caso real.

## O que já foi corrigido

Conferido com um RabbitMQ 4.4.2 real: 21 chamadas do dashboard deram a mesma resposta direto, por rota HTTP e HTTPS, por rota com prefixo e por serviço com a porta HTTP. No navegador, a fila e a exchange abriram.

- **Caminho:** chega como foi escrito. A exceção é um `%2F` que levaria a outra rota do mesmo domínio, que continua saindo como `%252F` para não contornar a senha dela.
- **Requisições:** os detalhes mostram o endereço enviado e, quando o destino não responde, o motivo.
- **502:** separa destino fora do ar, HTTPS que falhou e destino que não fala HTTP.
- **Conexões paradas:** o limite de 10 minutos vale só até a resposta começar. WebSocket e SSE mudos seguiram abertos por 12 minutos, até o fim do teste.
- **gRPC sem TLS no destino:** funciona por HTTPS e em porta de serviço marcada como HTTP. **Continua sem funcionar** a chamada sem TLS a uma rota: ela precisa de HTTPS na rota, ou de um serviço.
- **Basic com Basic:** no navegador, a senha da rota abre uma sessão. Clientes sem cookies continuam mandando só um dos dois.
- **Porta ocupada:** a mensagem diz que o nome pode responder sem passar pelo Severino. O Severino não tem como tomar a porta; a saída é usar outra no serviço.
- **Portas conhecidas:** entraram 1883, 5671, 8883 e 61613. O aviso ainda só aparece ao criar a rota.

- **Requisições (itens 1 a 3 do uso diário):** busca, filtro por status, serviços e rotas curinga no filtro por nome, e "Ver requisições" no menu da rota e do serviço. O método não tem filtro próprio: a busca o encontra.
- **Requisições em andamento:** antes, só entrava na lista o que já tinha terminado, e um destino travado não deixava rastro. Agora a linha aparece quando a chamada chega.
- **HTTPS que falha:** uma chamada HTTPS a uma rota sem HTTPS, ou a um nome sem certificado, não deixava rastro. Agora aparece com o motivo. **Limite:** um cliente que só confere o certificado depois do handshake, como o do .NET, parece uma conexão normal para o Severino, e a recusa dele não aparece.

Seguem abertos: a saúde que só confere a porta e os itens 4 a 10 do uso diário.

## O que esta análise não cobriu

- A causa bate com o relato, mas o RabbitMQ onde o problema apareceu não foi examinado.
- O cenário do RabbitMQ em outro IP da rede e o Kafka, que anuncia os próprios endereços aos clientes.
