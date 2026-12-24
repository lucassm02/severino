# Fase 15: Saber o que falhou e voltar atrás

Quatro lacunas antes da 1.0: a edição de uma rota perdia o caminho do destino, o verde só dizia que a porta abria, ninguém dizia em que ponto um endereço parava, e as cópias da configuração só serviam para quem abrisse a pasta.

**Estado:** implementada, na 0.9.0-rc.1; falta o [guia manual](../testes/fase-15-diagnostico.md).

## Caminho no destino

O destino `http://localhost:3000/v1` sempre funcionou, mas o formulário só tinha esquema, host e porta: editar a rota apagava o `/v1`. Agora ele tem campo próprio, em **Avançado › Caminho no destino**, e a lista o mostra.

## Saúde

| Estado | Quer dizer |
|---|---|
| Respondendo | a porta abre e, com caminho de verificação, ele responde 2xx ou 3xx |
| Respondendo com erro 500 | a porta abre, mas as últimas 3 respostas ou mais foram 5xx |
| Erro 503 em /health, ou Sem resposta em /health | o caminho de verificação falhou |
| Fora do ar | a porta não abre |

- **Sem caminho de verificação, o Severino não pergunta nada ao app.** Ele observa as respostas que já passam pelo proxy, de rotas e de portas de serviço HTTP. Uma resposta que não seja 5xx limpa o estado. As páginas de erro do próprio Severino não contam.
- **Com ele (`healthPath`, por rota), a pergunta decide.** É um GET a cada 5 segundos, direto ao destino, com o Host que a rota envia. O caminho parte da raiz do servidor, sem o caminho do destino. Não passa por regras, senha nem Requisições.
- **Aviso na bandeja.** Falhar no caminho de verificação conta como fora do ar. Erros vistos no tráfego só mudam a lista: um erro em desenvolvimento é rotina.

`healthPath` vai nos backups e arquivos de projeto. Uma versão anterior do Severino ignora o campo.

## Testar endereço

Fica no menu de cada rota, serviço e nome do DNS, e em **Configurações › Manutenção**. Aceita `meuapp.sev/api`, `https://meuapp.sev` ou `banco.interno:5432`, do Severino ou não. O código fica em `AddressTester.cs`.

| Etapa | O que confere |
|---|---|
| Nome | se é rota, serviço ou entrada DNS; desligado, de outro ambiente, em pausa, sem rota para o caminho |
| IP no Windows | se o nome resolve para o endereço certo, e se o proxy do Windows desviaria o navegador |
| Porta | se alguém responde nela, e quem a ocupa quando não é o Severino |
| Certificado | se o Windows confia nele e se é desse nome |
| Destino | se o app aceita conexões, ou se a pasta existe |
| Resposta | o status de um GET, sem seguir redirecionamento |

O destino é testado mesmo quando algo falha antes: é o que separa "o app caiu" de "o nome não chega aqui". O teste não muda nada, mas a última etapa é uma requisição de verdade e aparece em Requisições.

## Versões anteriores

**Configurações › Manutenção** lista as cópias que o Severino já fazia antes de cada mudança, com o que volta, sai ou muda em cada uma.

- **O que volta:** rotas, serviços, DNS, fontes, projetos e o ambiente ativo. Portas, tema, idioma e WSL ficam.
- **Dá para desfazer:** o estado atual vira a cópia mais nova.
- **Só aparecem versões diferentes da atual**, sem repetir as que só mudaram o tema.
- **Quantas ficam:** as 20 mais recentes e, antes delas, a última de cada dia por 14 dias. Eram 5, e a verificação diária de versão gastava uma.

## Versões candidatas

O workflow Release ganhou a opção `candidate`: publica `X.Y.Z-rc.N` como pré-lançamento. O site e o aviso de versão nova continuam na última final. Quem usa uma candidata recebe o aviso quando a final sai; de uma candidata para outra, a atualização é manual.

## Fora desta fase

- **Caminho de verificação em serviços.** As portas HTTP já têm a observação das respostas.
- **Testar de dentro do WSL.** O teste segue o caminho do Windows.
- **Voltar só uma parte de uma versão.** Restaurar e refazer o resto é raro o bastante.
