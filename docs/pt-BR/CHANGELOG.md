# Changelog

[English](../../CHANGELOG.md) | **Português**

Todas as mudanças relevantes do Severino ficam neste arquivo.

O formato segue o [Keep a Changelog](https://keepachangelog.com/pt-BR/1.1.0/), e o projeto adota o [Versionamento Semântico](https://semver.org/lang/pt-BR/spec/v2.0.0.html).

## [Unreleased]

## [0.9.0-rc.1] - 2026-12-23

Uma versão candidata, para experimentar antes da 0.9.0 final. O app oferece a final quando ela sair.

### Adicionado

- A saúde da rota também olha as respostas: três erros do servidor seguidos mostram a rota como **Respondendo com erro 500**, em vez de verde. Vale também para portas HTTP de serviços.
- A rota pode ter um caminho de verificação, como `/health`, em **Avançado**: o Severino o pede ao destino a cada 5 segundos, e o aviso na bandeja passa a contar com ele.
- **Testar endereço**, no menu de rotas, serviços e entradas DNS e em Configurações › Manutenção: segue o nome, o IP, a porta, o certificado, o destino e a resposta, e diz onde parou e o que fazer.
- **Versões anteriores**, em Configurações › Manutenção: volta rotas, serviços e DNS para como estavam antes de uma mudança, mostrando primeiro o que volta, sai ou muda.
- O caminho no destino tem campo próprio, em **Avançado**, e aparece na lista.
- A rota pode mandar ao destino um Host escrito à mão, para um Ingress ou um servidor que escolhe o site pelo nome. Fica junto das outras duas opções, o do destino e o original, em **Avançado › Host enviado ao destino**.
- Apps em rotas que retiram o caminho recebem `X-Forwarded-Prefix`, que muitos frameworks usam para montar links.
- Os detalhes da requisição mostram redirecionamentos, cookies e HSTS como o app enviou, quando o Severino os alterou.

### Alterado

- O Severino guarda as últimas 20 cópias da configuração, e a última de cada dia por duas semanas. Eram 5, e a verificação diária de versão gastava uma.
- O navegador não recebe mais o HSTS que um app envia: ele continuaria forçando o HTTPS depois de você desligar. Uma regra de cabeçalho ainda pode enviá-lo.

### Corrigido

- Editar uma rota não apaga mais o caminho do destino, como em `http://localhost:3000/v1`.
- Redirecionamentos com o endereço do próprio app, como `http://localhost:3000/login`, mantêm o navegador na rota, também por HTTPS. Numa rota que retira o caminho, ele volta.
- Cookies para `localhost` ou outro domínio, que o navegador recusava, agora são aceitos, e o caminho deles segue o da rota.
- Regras de cabeçalho para `X-Forwarded-*` funcionam: antes eram sobrescritas.

## [0.8.0] - 2026-12-23

### Adicionado

- As chamadas do WSL passam pelo Severino: um agente pequeno nas distros escolhidas as traz até o Windows, em qualquer modo de rede. As rotas web também funcionam lá, dá para chamar apps do Windows, HTTPS, regras e senhas valem, e as chamadas aparecem em Requisições com o selo **WSL**. Configurações › WSL mostra o agente, os nomes ativos e o que ficou de fora, com o motivo. Com o Severino aberto, o WSL não desliga a distro por inatividade.
- A importação lembra de cada fonte (contexto do Kubernetes ou Docker): ambiente, formas de nome e o que fazer com serviços novos. Os que surgem nos namespaces ou projetos do Compose de onde você importa são sugeridos na aba Serviços, adicionados sozinhos ou ignorados, como você escolher.
- A janela de importar deixa escolher o contexto do Kubernetes e o do Docker, sem mudar o atual.
- As portas diretas são testadas antes de serem oferecidas: um serviço do Kubernetes que não responde do Windows vai por port-forward, em vez de ser importado quebrado.
- Docker: containers parados, réplicas como um serviço só, containers na rede do host, Docker em outras máquinas, e o nome `servico.projeto`, que separa o `db` de dois projetos.
- Ingress do Kubernetes: hosts com TLS vão ao controlador por HTTPS, e Traefik, HAProxy, Contour, Envoy e Kong também são encontrados.
- As portas que parecem HTTP podem passar pelo proxy já na importação.
- A janela de importar tem um campo de ambiente: os serviços e as rotas de Ingress importados vão para ele, e os nomes só conflitam com itens do mesmo ambiente ou sem ambiente.
- A aba Serviços mostra por que não deu para consultar uma origem e quais serviços não foram mais encontrados nela.
- Um serviço com várias portas diz qual delas está sem resposta.
- Os detalhes da requisição mostram o endereço enviado ao destino, ao lado do que o navegador pediu, e por que um destino não respondeu.
- Requisições mostra uma requisição assim que ela chega: uma que trava aparece como **aguardando**, com há quanto tempo e por qual destino, e um SSE aberto mostra o status. Quem desiste antes da resposta aparece como 499.
- Chamadas HTTPS que falham antes de virar requisição aparecem em Requisições com o motivo: HTTPS desligado na rota ou no serviço, nome fora da CA, nenhuma rota com o nome, ou um cliente que recusou o certificado.
- Requisições ganhou busca, filtro por status e os serviços no filtro por nome, junto das rotas. **Ver requisições**, no menu da rota ou do serviço, abre a aba já filtrada.
- Servidores gRPC sem TLS funcionam atrás de uma rota com HTTPS e em portas de serviço marcadas como HTTP. Chamadas sem TLS a uma porta dessas vão direto a ela, sem as regras.

### Alterado

- A janela de importar agrupa os serviços por namespace ou projeto, que dá para recolher e marcar de uma vez, e filtra o que já foi importado.
- As mudanças no Kubernetes são percebidas na hora, em vez de a cada 30 segundos, e atualizar não depende mais do contexto atual do `kubectl`.
- Um container parado aparece diferente de um removido, e dá para remover juntos os serviços não encontrados.
- No WSL, os serviços não vão mais direto ao destino por regras de iptables; o agente as substitui. Gerar o instalador agora exige o Go.
- Acompanhar Docker e Kubernetes, e manter um port-forward rodando, não inicia mais uma distro WSL parada. O Severino espera por ela e avisa.
- Um serviço só conta como respondendo quando todas as portas dele respondem, não só a primeira.
- A página 502 separa um destino fora do ar, um cujo HTTPS falhou e um que não fala HTTP.
- Quando outro programa ocupa a porta de um serviço, a mensagem diz que o nome pode responder direto dele, sem o Severino.
- O formulário de rota também sugere um serviço para MQTT, STOMP e a porta TLS do RabbitMQ.

### Corrigido

- O caminho da requisição chega ao destino como foi escrito. Uma barra codificada (`%2F`) chegava como `%252F`, e o dashboard do RabbitMQ respondia 404 ao abrir filas e exchanges; `%2B` e `%3A` também eram alterados.
- Conexões WebSocket e SSE sem tráfego por 10 minutos eram encerradas. O limite agora vale só para a espera até o destino começar a responder.
- O filtro de Requisições de uma rota curinga não casava com nada.
- Uma chamada HTTPS a uma porta de serviço marcada como HTTP, com o HTTPS do serviço desligado, recebia uma resposta que nenhum cliente entende. Agora a conexão termina na hora.
- Apps com Basic Auth próprio não funcionavam atrás de uma rota com Basic Auth. No navegador, a senha da rota agora abre uma sessão e deixa o cabeçalho para o app.
- Trocar de ambiente podia deixar no arquivo hosts as entradas DNS do ambiente anterior, e levava até 15 segundos para trocar as rotas.
- Um bloco do arquivo hosts alterado ou removido por outro programa é percebido e escrito de novo.
- Um serviço do Kubernetes que mudava de NodePort para ClusterIP perdia as portas ao atualizar. Agora ele passa por um port-forward, e importar de novo volta ao acesso direto quando houver porta.
- Containers que mudavam com o Severino fechado, ou com o Docker fora do ar, ficavam com as portas antigas até o próximo evento do Docker.
- Um serviço por port-forward aparecia respondendo mesmo quando o pod não respondia.
- Um port-forward ou `docker events` que sobrava quando o Severino era encerrado à força agora é finalizado, em vez de segurar as portas locais.
- Tirar uma distro WSL das escolhidas podia remover as regras das outras.
- Algumas mensagens do Helper, do port-forward e do script do WSL apareciam em português no app em inglês.

## [0.7.1] - 2026-10-13

### Corrigido

- O editor de serviço avisava que um nome de uma parte só, como `pedidos`, estava fora da CA mesmo quando a CA o cobria.

## [0.7.0] - 2026-10-13

### Adicionado

- Portas HTTP nos serviços: uma porta marcada como **HTTP** passa pelo proxy e ganha HTTPS pela CA local (`https://nome` responde pela porta HTTP principal, e cada porta HTTP aceita TLS no próprio número), as regras das rotas e as requisições com detalhes em Requisições. O Host do app continua chegando ao destino. Atualizar do Docker e do Kubernetes mantém as marcas. No WSL as portas continuam indo direto ao destino.
- Clicar no nome de um serviço abre no navegador, como numa rota; com várias portas web, um menu lista os endereços, e o menu ⋯ do card ganha **Abrir no navegador**. Portas de banco e de fila ficam de fora.
- Segurança nas rotas, no editor da rota: aberta, tela de senha do Severino (cookie de sessão até o navegador fechar, no máximo 12 horas), Basic Auth ou cabeçalho obrigatório, como `X-Api-Key`. Só ficam guardados hashes da senha e da chave. O card da rota mostra o modo, e rotas de pasta também ficam protegidas.

### Alterado

- Os campos de endereço, destino e porta tiram o que vem junto ao copiar um endereço, ao colar ou ao sair do campo: o `http://` do começo, o caminho, o `:` que sobra depois do IP, a porta com os dois-pontos. A porta que veio com o destino vai para o campo de porta, e `https://` escolhe HTTPS.

## [0.6.0] - 2026-10-13

### Adicionado

- Detalhes da requisição: clicar numa linha de Requisições abre os cabeçalhos, os tamanhos, para onde ela foi e, com **Capturar conteúdo** ligado, os primeiros 64 KB de cada corpo de texto. **Copiar como curl** (PowerShell ou bash), **Repetir** e **Exportar HAR**.
- Avisos de saúde: rotas e serviços com **Avisar quando parar de responder** ganham um aviso na bandeja depois de 15 segundos sem resposta, e outro quando voltam. Clicar abre a aba. Configurações › Geral desliga todos.
- Regras por rota, na seção **Regras** do editor da rota: liberar CORS (o Severino responde o preflight), pôr ou tirar cabeçalhos na ida e na volta, esperar antes de repassar e falhar de propósito com 429, 500, 502, 503 ou 504 em parte das requisições. Cada regra ligada aparece como selo no card da rota.
- Pasta como destino de uma rota: o Severino serve os arquivos dela, com index.html, sem cache e, para apps de página única, páginas desconhecidas indo para o index.html. Rotas por caminho, HTTPS e as regras por rota também valem para pasta.
- Ambientes: rotas, serviços e entradas DNS podem ser de um, como `producao` ou `staging`, e o mesmo nome pode existir em vários. Só o ambiente ativo vale (com os itens sem ambiente); a barra de status e a bandeja trocam, e hosts, proxy, serviços e WSL acompanham na hora. `Get-SeverinoEnvironment` e `Set-SeverinoEnvironment` no PowerShell.
- Arquivo do projeto: um `severino.json` no repositório declara as rotas, serviços e entradas DNS do projeto. Solte o arquivo na janela, abra em Configurações › Projetos ou rode `Import-SeverinoProject`; uma prévia mostra o que entra, muda e sai antes de aplicar, e aplicar de novo só mexe nos itens do projeto. **Salvar como projeto…** num grupo de rotas, ou `Export-SeverinoProject`, gera um.
- CA local confiável no WSL: Configurações › WSL instala nas distros escolhidas (update-ca-certificates ou update-ca-trust, e NODE_EXTRA_CA_CERTS para o Node), acompanha a reemissão e tira ao desligar, quando a CA sai, e no Limpar tudo e no desinstalador.

### Alterado

- Clicar no aviso de versão nova na bandeja abre a janela.
- Os arquivos de backup agora são da versão 3; versões anteriores do Severino não os leem.

### Corrigido

- Os editores (rota, serviço, entrada DNS) e o assistente de primeiro uso às vezes abriam em branco, só com a moldura e o cursor de texto.

## [0.5.1] - 2026-10-11

### Corrigido

- "Sair" na bandeja deixava o menu congelado na tela e o processo aberto.
- A aba DNS tem menos texto: dicas de seção mais curtas, um estado vazio compacto, o "ler de novo" junto ao título da seção e sem o selo "fora do Severino" repetido em cada linha.
- A barra de rolagem das listas não cobre mais os botões dos cards.

## [0.5.0] - 2026-10-10

Primeira versão publicada.

### Adicionado

- Rotas: um domínio, como `meuapp.sev`, leva a um app local por um proxy reverso que escuta só em `127.0.0.1` e `::1`, com o nome gravado num bloco próprio do arquivo hosts.
- Rotas por caminho: `meuapp.sev/api` vai para outro destino que o resto do domínio, com a opção de tirar o caminho antes de repassar.
- Rotas curinga: `*.meuapp.sev` atende qualquer nome abaixo, respondido por um DNS do serviço auxiliar em `127.53.0.1` e por regras NRPT do Windows.
- Grupos de rotas, com uma chave que liga ou desliga o grupo inteiro e um menu para renomear ou desfazer o grupo.
- HTTPS por uma autoridade certificadora local ECDSA P-256, com Name Constraints restritos aos domínios das rotas, chave protegida por DPAPI e instalada só na conta do usuário.
- Redirecionamento de HTTP para HTTPS com 307, nunca 301 nem HSTS.
- Serviços: nomes que levam direto a uma porta, em qualquer protocolo (Postgres, Redis, gRPC), cada um num endereço de loopback próprio.
- Importação de serviços do Kubernetes (NodePort, ClusterIP por `kubectl port-forward` gerenciado, hosts de Ingress como rotas) e de containers do Docker, no Windows ou numa distro do WSL.
- Acompanhamento dos serviços importados: eventos do Docker e consulta ao Kubernetes a cada 30 segundos corrigem portas sozinhos.
- Apps no WSL chamam os serviços pelo nome, nas distros escolhidas.
- Aba DNS: entradas que levam um nome direto a um IP e valem com o app fechado. IPs privados entram na hora; IP público e curinga pedem confirmação de administrador do Windows.
- As linhas do hosts que não são do Severino aparecem marcadas; editar ou remover uma delas pede confirmação e deixa um comentário no hosts.
- Nomes do DNS como destino de rotas e serviços, com o IP à vista e links entre as abas.
- O formulário de rota sugere criar um serviço quando a porta é de um banco ou fila, e uma entrada DNS quando o destino é um IP da rede.
- Aba Requisições, com o log em memória do que passou pelo proxy e pelos serviços.
- Ícone na bandeja com a lista de rotas e uma pausa que devolve os domínios à internet.
- Módulo PowerShell que fala com o app aberto: `New-SeverinoRoute`, `Set-SeverinoDns`, `Disable-SeverinoRoute -Group` e outros.
- Backup de rotas, serviços e entradas DNS num arquivo JSON.
- Assistente de primeiro uso, que confere a porta 80, o serviço auxiliar e o proxy do sistema.
- Aviso de versão nova: o app consulta a última release no GitHub ao abrir e uma vez por dia, e avisa no topo da janela e na bandeja. **Atualizar agora** baixa o instalador, confere o SHA-256 publicado pelo GitHub, instala em silêncio e abre o app de novo, mantendo rotas, serviços e configurações. A consulta pode ser desligada em Configurações › Sobre.
- Inglês e português: o app, o instalador e as páginas de erro do proxy seguem o idioma do Windows, e Configurações › Geral deixa escolher.
- "Limpar tudo" e o desinstalador tiram o que o Severino colocou no Windows.
- Instalador para Windows 10 e 11, 64 bits.
- Site em <https://lucassm02.github.io/severino/>, em inglês e em português, com vídeo de apresentação e imagens para redes sociais.

[Unreleased]: https://github.com/lucassm02/severino/compare/v0.9.0-rc.1...HEAD
[0.9.0-rc.1]: https://github.com/lucassm02/severino/compare/v0.8.0...v0.9.0-rc.1
[0.8.0]: https://github.com/lucassm02/severino/compare/v0.7.1...v0.8.0
[0.7.1]: https://github.com/lucassm02/severino/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/lucassm02/severino/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/lucassm02/severino/compare/v0.5.1...v0.6.0
[0.5.1]: https://github.com/lucassm02/severino/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/lucassm02/severino/releases/tag/v0.5.0
