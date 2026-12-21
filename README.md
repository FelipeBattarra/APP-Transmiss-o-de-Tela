# Transmissão de Tela

## ⬇️ [Baixar o instalador (Windows)](https://github.com/FelipeBattarra/APP-Transmiss-o-de-Tela/raw/main/instalador/TransmissaoDeTela-win-Setup.exe)

Baixe, dê dois cliques e siga a seção [Instalar](#instalar). O arquivo fica na pasta [`instalador/`](instalador/) deste repositório (versão 0.3.1).

---

App para Windows que transmite uma **janela** ou a **tela inteira** para outros PCs da **mesma rede local (LAN)**, com áudio por aplicativo. O fluxo e as opções seguem o estilo da transmissão do TeamSpeak: escolher a fonte, ajustar qualidade e áudio, e iniciar ao vivo.

Nada passa pela internet: quem assiste conecta direto no PC de quem transmite, com tudo criptografado.

## Requisitos

- Windows 10 versão 2004 (ou mais novo) ou Windows 11, 64 bits.
- O instalador baixa o .NET 10 Desktop Runtime se ele ainda não estiver instalado.
- Placa de vídeo com codificação H.264 (NVIDIA, AMD ou Intel) é recomendada. Sem ela, o app usa o x264 por software.

## Instalar

Baixe o [instalador](https://github.com/FelipeBattarra/APP-Transmiss-o-de-Tela/raw/main/instalador/TransmissaoDeTela-win-Setup.exe) e rode nos dois PCs. Se o instalador pedir o .NET 10, aceite: ele instala sozinho.

Para publicar uma versão nova: crie uma tag `vX.Y.Z` (ex.: `git tag v0.2.0 && git push --tags`). O GitHub Actions gera o instalador e cria a release na página Releases. Cada push na `main` também gera o instalador em Actions → build → Artifacts.

Na primeira vez, o Windows pergunta se o app pode usar a rede: marque **Redes privadas**. Como o instalador não é assinado, o SmartScreen pode avisar: clique em **Mais informações → Executar assim mesmo**.

## Usar

**Para transmitir**
1. Clique em **Transmitir minha tela**.
2. Escolha uma janela em **Aplicações** ou um monitor em **Telas**, e clique em **Próximo**.
3. Ajuste a qualidade (predefinição, resolução, FPS, taxa de bits), o áudio (só os apps marcados ou todo o sistema) e o limite de espectadores.
4. Clique em **Iniciar ao vivo**. Na tela principal aparecem os espectadores, com a opção de remover alguém ou mudar a qualidade sem derrubar ninguém.

**Para assistir**
1. O outro PC aparece em **PCs na rede** com o selo **AO VIVO**. Clique em **Assistir**.
2. Na primeira vez, os dois PCs mostram um **código de 6 dígitos**. Confira se é o mesmo nos dois e confirme. Depois disso, não pede mais.
3. Na janela de quem assiste: **F11** ou duplo clique para tela cheia, volume no topo.

Se o outro PC não aparecer, use **Conectar por IP** com o endereço mostrado no rodapé do app do outro PC.

## Segurança

- Cada PC tem uma identidade própria (chave ECDSA P-256), guardada protegida pelo Windows (DPAPI).
- A primeira conexão entre dois PCs exige confirmar o mesmo código nos dois lados. O código é calculado com um esquema de compromisso, então um invasor no meio da rede não consegue forjar códigos iguais.
- Depois de pareados, a identidade do outro PC fica fixada: um impostor é recusado.
- Toda a comunicação usa TLS (1.3 no Windows 11, 1.2 no Windows 10) com autenticação dos dois lados.
- Quem assiste só recebe imagem e som: não existe controle remoto.
- Opcional: **Aprovar cada espectador**, para autorizar cada entrada mesmo de PCs pareados.
- Limites contra abuso: tamanho máximo de mensagem, um pareamento por vez, no máximo 5 tentativas falhas por minuto.
- O app avisa quando a rede está marcada como Pública no Windows.

Para revogar um PC: **Dispositivos confiáveis → Remover**.

## Problemas comuns

| Problema | O que fazer |
|---|---|
| O outro PC não aparece na lista | Os dois precisam estar na mesma rede e com o app aberto. Confira o firewall (redes privadas) ou use **Conectar por IP**. |
| Tela preta para quem assiste | Janelas minimizadas não são capturadas. Alguns jogos em tela cheia exclusiva também não: use o modo janela sem bordas ou transmita a **Tela** inteira. |
| Borda amarela na janela transmitida | É do Windows 10, mostra que a janela está sendo capturada. No Windows 11 ela não aparece. |
| Imagem travando no Wi-Fi | Reduza a taxa de bits ou use cabo. |
| Ping alto / FPS caindo pela VPN (Radmin, Hamachi etc.) | O app baixa a taxa de bits sozinho quando a conexão aperta (aparece "rede apertada" na tela de quem transmite). Pela internet, comece com 720p 30 fps e 2500 kbps. No Radmin, confira se a conexão com o outro PC é direta: se for por "relay", a banda é bem limitada. |
| Algo estranho | **Abrir pasta de logs** na tela principal. |

Os dados do app ficam em `%LOCALAPPDATA%\TransmissaoDeTela` (configurações, identidade, dispositivos confiáveis e logs).

## Desenvolvimento

```
src/Transmissao.Core    Protocolo, segurança, rede, configurações, mixer (multiplataforma)
src/Transmissao.Media   H.264 (FFmpeg) e Opus (multiplataforma)
src/Transmissao.App     App WPF: captura, áudio do Windows, telas
tests/                  Testes (rede, pareamento, mídia e ponta a ponta)
docs/PLANO.md           Plano e decisões do projeto
```

```bash
dotnet test tests/Transmissao.Tests          # qualquer SO
dotnet test tests/Transmissao.MediaTests     # Linux com ffmpeg 6.1 instalado (Ubuntu 24.04)
dotnet build src/Transmissao.App             # compila também no Linux (EnableWindowsTargeting)
```

O vídeo usa as DLLs do FFmpeg 7.1 (build GPL do pacote `Sdcb.FFmpeg.runtime.windows-x64`), por isso o app é distribuído sob GPL-3.0 para uso pessoal.
