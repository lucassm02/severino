# Fase 15: guia de teste

Confere a [Fase 15](../specs/fase-15-diagnostico.md). Leva uns 15 minutos.

## 1. Caminho no destino

1. Crie uma rota e, em **Avançado**, informe `/v1` em **Caminho no destino**.
   - A lista mostra `localhost:3000/v1`, e o app recebe `/v1/…`.
2. Edite a rota, mude só a porta e salve.
   - O `/v1` continua lá.

## 2. Saúde

1. Faça o app responder 500 e recarregue a página três vezes.
   - A rota passa a **Respondendo com erro 500**. Com o app corrigido, a próxima resposta boa limpa o estado.
2. Informe `/health` em **Caminho de verificação** e ligue **Avisar quando parar de responder**.
   - Com o `/health` em erro, a rota mostra **Erro 503 em /health**, e o aviso chega à bandeja em uns 15 segundos.
   - Quando ele volta, chega o segundo aviso.

## 3. Testar endereço

1. No menu de uma rota que funciona, escolha **Testar**: tudo certo.
2. Pare o app e teste de novo: o problema está em **Destino**.
3. Desligue a rota e teste em **Configurações › Manutenção**: o problema está em **Nome**.
4. Teste `https://` numa rota sem HTTPS: o problema está em **Certificado**.
5. Teste um serviço, uma entrada DNS sem porta e outra com porta.
6. Use **Copiar resultado** e cole num editor.

## 4. Versões anteriores

1. Apague uma rota e mude outra. Em **Configurações › Manutenção**, abra **Ver versões**.
   - A primeira versão mostra o que muda, e a seguinte mostra também a rota apagada em **Volta**.
2. Volte para ela.
   - A rota aparece e responde, e o tema e as portas não mudaram.
3. Abra de novo e volte para a primeira da lista: desfaz.

## 5. Versão candidata

1. Instale a 0.9.0-rc.1 por cima da 0.8.0.
   - Rotas, serviços e DNS continuam, e **Configurações** mostra **Severino 0.9.0-rc.1**.
2. **Verificar atualizações** diz que é a mais recente.
