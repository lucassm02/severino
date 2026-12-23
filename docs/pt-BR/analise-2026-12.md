# Análise do Severino 0.7.1: funcionalidades, problemas e próximos passos

**Data:** 2026-12-23. **Status:** proposta, sem decisão tomada. O que for aprovado ganha spec em [specs/](specs/). Continua em [protocolos e uso diário](analise-protocolos-e-uso.md), já implementada em parte.

Cada achado diz de onde vem:

- **Medido:** testado numa máquina com WSL 3.0.5 em modo de rede espelhado.
- **Código:** concluído pela leitura do código, sem reproduzir com o app rodando.
- **Hipótese:** precisa de um teste antes de virar trabalho.

## Resumo

1. **O agente no WSL ainda faz sentido, mas com outro desenho.** Em vez de um segundo Severino no Linux, como em [ideias.md](ideias.md), basta um repassador pequeno que leva as conexões ao Severino do Windows por um túnel dentro do `wsl.exe`. O túnel foi medido e funciona.
2. **Há oito problemas que o app não mostra, e mais duas suspeitas.** Os piores: o DNS pode ficar no ambiente anterior depois de uma troca, um serviço pode perder todas as portas ao atualizar, e o acompanhamento religa distros paradas.
3. **A importação parece amadora por causa do modelo, não da tela.** Ela tira uma foto da fonte. Falta a fonte existir no Severino, com ambiente, regra de nomes, estado e último erro.

Ordem recomendada: corrigir os problemas mascarados, fazer o agente e depois refazer a importação.

## O que existe hoje

| Área | O que faz | Limite principal |
|---|---|---|
| Rotas | domínio, caminho, curinga, pasta, grupos, HTTPS, CORS, cabeçalhos, atraso, falha, senha | no WSL, só em modo espelhado |
| Serviços | nome e porta por TCP; portas HTTP passam pelo proxy | só TCP; no WSL, sem proxy e sem destinos no Windows |
| Kubernetes | NodePort, LoadBalancer, `externalIPs`, port-forward, hosts de Ingress | só o contexto atual; Ingress só em HTTP |
| Docker | portas publicadas, nomes do Compose, eventos | não vê containers parados, redes nem contextos remotos |
| DNS | nome para IP, curinga, linhas de fora do Severino, aprovação de IP público | cadastro um a um; não confere se o nome resolve |
| Ambientes | o mesmo nome em produção e staging, com troca rápida | a importação não conhece ambientes |
| Projetos | `severino.json` com prévia e reaplicação | só exporta serviços usados por alguma rota |
| WSL | nomes dos serviços e CA confiável nas distros escolhidas | ver a seção do WSL |
| Requisições | log com o que está em andamento e as falhas de HTTPS, busca, filtros, detalhes, curl, repetir, HAR | sem frames de WebSocket |
| Saúde | aviso na bandeja quando cai e quando volta | testa só a conexão TCP |
| Outros | PowerShell, backup, atualização, assistente, inglês e português | instalador sem assinatura |

## WSL para Windows

### O que acontece hoje

| De dentro do WSL, em modo espelhado | Resultado | Origem |
|---|---|---|
| Porta do Windows em `127.0.0.1` | responde | medido |
| Porta do Windows em `127.77.0.2`, a faixa dos serviços | não conecta | medido |
| Porta do Windows em `::1` | não conecta | medido |
| Nome do hosts do Windows com IP de rede | resolve igual | medido |

Em NAT, o `127.0.0.1` do Windows também fica fora de alcance, como a [Fase 4](specs/fase-4-servicos.md) registrou.

O Severino contorna isso com `iptables`, indo direto ao destino. Só que `WslCallerScript.Reachable` descarta os serviços cujo destino é o loopback do Windows. **Um app rodando no Windows, portanto, não tem caminho a partir do WSL em nenhum dos modos.** Configurações › WSL mostra só a contagem dos que entraram e não diz quais ficaram de fora.

### O agente de `ideias.md` não resolve este caso

O desenho registrado põe um proxy completo na distro, e o próprio texto avisa que em NAT ele não alcança o localhost do Windows. Ele também exige levar o proxy para o Linux e gravar certificados na distro.

### Desenho recomendado: um repassador

```
app no WSL → pedidos.loja:80 → agente em 127.77.0.5:80
           → túnel na entrada e saída do wsl.exe
           → Severino.App → 127.77.0.5:80 no Windows → caminho de sempre
```

- **O agente só escuta e repassa bytes.** Regras, HTTPS, segurança, log e certificados continuam só no Windows, com o código atual.
- **Serviços** usam o mesmo `127.77.x.y` do Windows. **Rotas** usam `127.77.0.1`, nas portas 80 e 443; a numeração dos serviços nunca usa o final `.1`.
- **Nada novo fica exposto:** sem porta em placa de rede, sem firewall e sem administrador no Windows.
- **Vale para NAT e espelhado**, com um caminho só para testar.
- **Substitui o `iptables`** e o `route_localnet`. Sobra o bloco no `/etc/hosts`.

Prova feita com um agente provisório em Python, de um arquivo:

| Medida | Resultado |
|---|---|
| Conexão nova com requisição HTTP | 2,9 ms na mediana, 3,9 ms no p95 |
| Transferência de 200 MB | cerca de 100 MB/s |
| 50 requisições ao mesmo tempo | 50 responderam |
| `Host` original | chegou intacto |

A prova rodou em modo espelhado. O túnel não usa a rede, então deve valer em NAT, mas isso falta medir.

### Instalar pelo Severino, sem serviço do systemd

A parte de clicar, escolher a distro e instalar como root continua como imaginada. A mudança é quem mantém o agente rodando:

- **O Severino copia** o binário para `/opt/severino/` como root e o troca quando a versão muda.
- **O Severino inicia** o agente pelo `wsl.exe`, e essa conexão é o próprio túnel. Um serviço do systemd ficaria no ar sem ter com quem falar quando o app fechasse, e precisaria de outro canal até o Windows.
- **Fechar ou pausar** encerra o agente e tira os nomes, como no Windows.

### Custos e cuidados

- A distro fica acordada enquanto o agente roda. Ele só deve subir numa distro que já esteja de pé, nunca religar uma parada.
- Um container da distro publicado no WSL faria WSL → Windows → WSL. É aceitável no começo; depois cabe a escolha "direto" por serviço.
- O binário Linux precisa de um job próprio na CI. Uma opção é C# com Native AOT, para reaproveitar o protocolo.
- Curinga em NAT continua resolvendo para o `127.0.0.1` da distro. Fica como limite conhecido da primeira versão.
- Containers como origem das chamadas continuam fora, como decidido em 2026-10-10.

### Pronto quando

1. Em NAT e em espelhado, `curl http://meuapp.sev` e `curl http://pedidos.loja` na distro chegam a apps do Windows e aparecem em Requisições.
2. HTTPS, regras e senha valem igual nos dois lados.
3. `wsl --shutdown` não é desfeito pelo Severino, e os nomes voltam quando a distro volta.
4. A tela diz, por distro, a versão do agente, os nomes ativos e o que ficou de fora, com o motivo.

## Problemas mascarados

> Os problemas 1 a 8 foram corrigidos depois desta análise, junto com as causas das suspeitas 9 e 10 (ver `[Unreleased]` no [CHANGELOG](CHANGELOG.md)). A 9 e a 10 não foram reproduzidas: nesta máquina, matar o `wsl.exe` já encerra o processo no Linux, e há uma distro só. A tabela descreve a versão 0.7.1.

| # | Problema | Efeito | Origem |
|---|---|---|---|
| 1 | `DnsSync.OnConfigChanged` compara com todas as entradas ligadas, e não com as do ambiente ativo | Se todas as entradas ligadas já estavam valendo, trocar para um ambiente sem DNS não regrava o hosts. O nome segue no ambiente anterior até outra mudança ou reinício do app. `HostsSync` tem o mesmo erro, mas se corrige em até 15 s | código |
| 2 | `ServiceImport.Refresh` aceita um service que passou de NodePort para ClusterIP | O serviço é gravado sem nenhuma porta e para de escutar | código |
| 3 | `ServiceWatcher` e `PortForwards` chamam `wsl.exe -d` sem ver se a distro está de pé | O Severino religa uma distro parada, contra a regra do projeto; o Kubernetes faz isso a cada 30 s | código |
| 4 | `ServiceWatcher` descarta erros e serviços sumidos | VPN caída, contexto trocado ou container removido não geram aviso; as portas envelhecem em silêncio | código |
| 5 | O Docker só é relido quando chega um evento | O que mudou com o app fechado, ou numa queda do `docker events`, não é corrigido | código |
| 6 | Saúde é só "a conexão TCP abriu", na primeira porta | Com port-forward, ela testa o `kubectl` local, e não o pod. As outras portas podem estar fora com o serviço verde | código |
| 7 | O estado do hosts vem da última gravação | Se outro programa apagar o bloco do Severino, a barra continua dizendo que está tudo certo | código |
| 8 | A importação ignora ambientes | Os nomes de staging são descartados porque produção já os usa, justo o caso que os ambientes resolvem | código |
| 9 | Um port-forward deixado por uma queda do app não é limpo antes de iniciar outro | A porta local fica presa e o novo pode reiniciar sem parar | hipótese |
| 10 | Distros WSL2 dividem a mesma rede | Tirar as regras de uma distro pode tirar as das outras | hipótese |

Dois menores: há textos em português fixos no código (`PortForwards`, `WslCallerScript`, `HelperRequestHandler`), que aparecem para quem usa em inglês; e o destino do Docker é sempre `127.0.0.1`, mesmo com a porta publicada em outro IP ou num contexto remoto.

## Importação de Kubernetes e Docker

### Por que parece amadora

A origem é um campo repetido em cada serviço. Não existe um lugar que diga "este é o cluster de staging, neste contexto, com estes namespaces, sincronizado há 10 s". Sem isso, não há onde guardar ambiente, regra ou erro.

### A mudança central: fontes

Uma **fonte** passa a ser um item do Severino, com nome, tipo, onde roda, contexto, ambiente, regra de nomes, seleção, última sincronização e último erro.

- **Conectar** troca o "importar": escolher onde, contexto e ambiente, ver o que foi encontrado e testar.
- **Seleção por regra:** itens marcados, um namespace, um projeto do Compose ou um label. Um service novo no namespace aparece como sugestão ou entra sozinho, conforme a escolha.
- **Mudanças com prévia:** novo, alterado, sumido. A prévia dos projetos já faz isso e serve de base.
- **Estado visível:** sincronizada, sem acesso, contexto ausente ou credencial vencida, com o que fazer em cada caso.

### Kubernetes

| Falta | Proposta |
|---|---|
| Só o contexto atual, e trocar de contexto quebra a atualização | listar os contextos e passar `--context` em todo comando |
| Cinco comandos a cada consulta, repetida a cada 30 s | `kubectl get --watch`, com releitura completa ao reconectar |
| NodePort dada como acessível sem teste | testar a conexão antes de importar; se falhar, oferecer port-forward. Em kind e nuvem, o IP do nó costuma ser inalcançável |
| Portas HTTP marcadas à mão | sugerir pelo `appProtocol`, nome e número da porta, com confirmação |
| Ingress só em HTTP e achado pelo nome do controlador | ler TLS e `ingressClass`; reconhecer Traefik e outros; depois, Gateway API |
| Sempre quatro nomes por service | escolher as variantes por fonte |

O `kubectl` continua sendo o caminho de acesso: a credencial já funciona nele, inclusive dentro do WSL.

### Docker

| Falta | Proposta |
|---|---|
| Lê o texto de `docker ps` | usar `docker inspect`, que traz IP publicado, redes, apelidos e saúde |
| Container parado some da lista | mostrar como parado e manter o serviço |
| Réplicas do mesmo serviço têm a mesma identidade | agrupar numa entrada só e avisar |
| Projetos com o mesmo `db` disputam o nome | nome por projeto, como `db.loja` |
| Sem contextos do Docker | listar os contextos e usar o host de cada um |
| Cadastro sempre pela tela | labels como `severino.host=meuapp.sev`, já em [ideias.md](ideias.md) |

## DNS

- **Cadastro em lote:** colar linhas no formato do hosts, com prévia e conflitos.
- **Adotar linhas de fora:** passar uma linha feita à mão para o Severino. Muda a decisão da [Fase 6](specs/fase-6-dns-e-extras.md) de não importar nada, então precisa de aprovação.
- **"Por que este nome vai para cá?"** Uma consulta que mostra quem responde (hosts, curinga, DNS da rede ou VPN), se há conflito e se o destino atende. É o maior ganho de confiança da aba.
- **Encaminhar um sufixo** para um servidor DNS, como `*.interno → 10.0.0.2`. Evita cadastrar host por host numa VPN e usa as regras NRPT que o Helper já cria. Exige UAC e revisão de segurança.
- **Organização:** grupos e filtro por ambiente, como nas rotas.
- **Conferência do arquivo:** reler os blocos do Severino e avisar quando mudarem por fora (problema 7).

## Ordem proposta

| Etapa | Conteúdo | Tamanho |
|---|---|---|
| 1. Confiança | problemas 1 a 8, testes de 9 e 10, textos fixos | pequeno a médio |
| 2. Agente no WSL | protocolo, binário, instalação, tela, retirada do `iptables` | grande |
| 3. Fontes | modelo de fontes, contextos, ambientes, prévia e estados | grande |
| 4. Descoberta | testes de acesso, HTTP sugerido, `docker inspect`, Ingress | médio |
| 5. DNS | lote, diagnóstico, grupos; depois, encaminhar sufixo | médio |

A etapa 1 vem antes porque o agente e as fontes dependem dela: os dois precisam saber se a distro está de pé e mostrar erro em vez de escondê-lo.

**Andamento em 2026-12-23:** etapas 1 e 2 implementadas. O desenho final do agente está no [spec da Fase 12](specs/fase-12-agente-wsl.md); ele difere deste texto num ponto, a regra local de `iptables`, que precisou ficar. As etapas 3 e 4 também estão implementadas, com o desenho no [spec da Fase 13](specs/fase-13-fontes.md).

## Decisões que faltam

1. O agente repassador substitui a ideia do agente completo? **Decidido: sim.**
2. O agente vive com o app aberto, sem systemd? **Decidido: sim.**
3. Um service novo numa fonte entra sozinho ou vira sugestão? **Recomendado: sugestão por padrão.**
4. O DNS pode adotar linhas do hosts feitas à mão? **Recomendado: sim, uma a uma e com prévia.**

## O que esta análise não cobriu

- Nenhum teste automatizado rodou durante a análise: a máquina não tinha o SDK do .NET.
- Não havia Severino configurado, `kubectl` nem cluster nesta máquina; a parte de Kubernetes vem do código e dos specs.
- O modo NAT não foi testado.
- O proxy, o Helper e os certificados foram lidos, sem uma auditoria de segurança.
