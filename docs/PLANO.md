# Plano: transmissão de tela via LAN (Windows)

App para transmitir uma janela ou tela inteira para outros PCs da mesma rede local, com fluxo e opções inspirados na tela de transmissão do TeamSpeak (selecionar fonte → configurar qualidade e áudio → iniciar ao vivo). Uso pessoal, mas com segurança tratada como requisito, não como extra.

## Escopo

**Dentro:**
- Transmitir uma **aplicação** (janela) ou uma **tela** (monitor), escolhida em miniaturas ao vivo.
- Quem assiste usa o mesmo app em outro PC Windows da LAN.
- Qualidade escolhida por quem transmite: predefinição, resolução, FPS, taxa de bits de vídeo e de áudio.
- Áudio por aplicativo (escolher quais apps entram), com volume individual e volume master.
- Limite de espectadores, lista de quem está assistindo, expulsar espectador.
- Toda a comunicação criptografada e só entre dispositivos pareados.

**Fora (por decisão):**
- Câmeras.
- Outros sistemas além do Windows.
- Transmissão pela internet (só LAN).
- Controle remoto do PC de quem transmite (o espectador só assiste, o que também reduz a superfície de ataque).

## Requisitos de sistema

- Windows 10 versão 2004 (build 19041) ou mais novo, x64. Windows 11 recomendado.
- Placa de vídeo com codificação H.264 por hardware (NVIDIA, AMD ou Intel) recomendada. Sem ela, usa o codificador por software, com mais uso de CPU.
- No Windows 10 a janela capturada ganha uma borda amarela (limitação do sistema). No Windows 11 dá para tirar.

## Tecnologia

| Parte | Escolha | Por quê |
|---|---|---|
| Linguagem e runtime | C# com **.NET 10 (LTS)** | Versão com suporte longo atual; acesso direto às APIs do Windows. |
| Interface | **WPF** + CommunityToolkit.Mvvm | Maduro, fácil de fazer o tema escuro personalizado. |
| Captura de janela/tela | **Windows.Graphics.Capture** (via CsWinRT) | API oficial usada por OBS e Discord; captura jogos e janelas na GPU. |
| Miniaturas ao vivo | **DWM Thumbnails** | Prévia ao vivo quase sem custo, como no seletor do print. |
| GPU, conversão e escala | **Direct3D 11** via Vortice.Windows | Redimensiona e converte BGRA → NV12 na própria GPU. |
| Codificação e decodificação de vídeo | **H.264 via Media Foundation** (Vortice.MediaFoundation) | Uma API só cobre NVIDIA, AMD e Intel por hardware, com fallback por software. Sem DLLs extras. Plano B: FFmpeg (FFmpeg.AutoGen). |
| Áudio por aplicativo | **WASAPI process loopback** (interop via CsWin32) | Captura o som de um processo específico, igual à lista de apps do print. |
| Lista de apps com áudio | **IAudioSessionManager2** | Lista as sessões de áudio ativas com nome e ícone. |
| Codec de áudio | **Opus** (biblioteca Concentus, C# puro) | Baixa latência, ótima qualidade de 64 a 256 kbps. |
| Rede | **TCP + TLS** (SslStream) com certificados fixados | Funciona no Windows 10 e 11. Na LAN quase não há perda de pacote, então TCP é simples e suficiente. QUIC foi descartado porque o .NET só o suporta no Windows 11. |
| Descoberta na LAN | **UDP multicast** + IP manual como alternativa | Acha os PCs sozinho; o IP manual cobre roteadores que bloqueiam multicast. |
| Instalador e atualização | **Velopack** com GitHub Releases | Instalador .exe e atualização automática a partir das releases do repositório. |
| Testes e build | xUnit + GitHub Actions (runner Windows) | Cada push gera um .zip pronto para testar nos seus PCs. |

## Arquitetura

```
PC que transmite                                     PC que assiste
┌──────────────────────────────┐                   ┌──────────────────────────┐
│ Captura (WGC) → D3D11 escala │                   │ Decodificação H.264 (GPU)│
│ → H.264 (GPU) ───┐           │   TLS sobre TCP   │ → janela D3D11           │
│                  ├→ Servidor ├──────────────────▶│                          │
│ Áudio por app →  │  (1 cópia │  (1 conexão por   │ Opus → mixer → alto-falan│
│ mixer → Opus ────┘  p/ cada) │   espectador)     │ (áudio é o relógio)      │
└──────────────────────────────┘                   └──────────────────────────┘
```

- **Codifica uma vez, envia para todos.** O vídeo é codificado uma única vez e cada espectador recebe uma cópia. O custo de rede é a taxa de bits × número de espectadores, por isso existe o limite de espectadores.
- **Conexão direta (P2P).** Cada espectador conecta direto em quem transmite. Não há servidor central.
- **Atraso baixo.** Codificador em modo de baixa latência, sem B-frames, com quadro-chave a cada 2 s e sob demanda quando alguém entra. Se um espectador ficar para trás, os quadros dele são descartados até o próximo quadro-chave, sem atrasar os outros. Meta: menos de 100 ms na rede cabeada.
- **Sincronia de áudio e vídeo.** Tudo leva carimbo de tempo do relógio de quem transmite. Quem assiste usa o áudio como relógio principal, com um pequeno buffer contra oscilação da rede.

### Estrutura do código

```
src/
  Transmissao.App/       Interface WPF (telas, tema, view models)
  Transmissao.Core/      Modelos, configurações, mensagens do protocolo
  Transmissao.Capture/   Listar janelas e monitores, miniaturas, captura WGC
  Transmissao.Media/     Vídeo (codificar/decodificar) e áudio (captura, mixer, Opus)
  Transmissao.Net/       Descoberta, conexão TLS, pareamento, servidor e cliente
tests/
  Transmissao.Tests/     Testes de protocolo, pareamento, configurações e mixer
```

## Segurança

1. **Identidade por dispositivo.** Na primeira execução o app gera um par de chaves (ECDSA P-256) e um certificado próprio. A chave privada fica protegida pelo Windows (DPAPI, só o seu usuário consegue ler).
2. **Pareamento por código.** Na primeira conexão entre dois PCs, os dois mostram o mesmo código de 6 dígitos e a pessoa confirma nos dois lados, como no pareamento Bluetooth. O código é derivado da própria conexão criptografada, com um passo de compromisso (um lado se compromete com um valor antes de ver o do outro). Assim, um invasor no meio não consegue forjar códigos iguais.
3. **Certificados fixados.** Depois do pareamento, cada PC guarda a impressão digital do certificado do outro. Conexões futuras são automáticas, e qualquer certificado diferente é recusado. Há uma tela de "Dispositivos confiáveis" para remover um PC.
4. **Tudo criptografado.** TLS 1.3 no Windows 11 e TLS 1.2 com cifras modernas (ECDHE + AES-GCM) no Windows 10, com autenticação mútua.
5. **Aprovação de quem assiste.** Quem transmite pode exigir aprovar cada espectador, mesmo pareado, ou aceitar pareados automaticamente.
6. **Rede restrita.** O instalador cria a regra do firewall só para redes **privadas**. O app avisa se a rede atual estiver marcada como pública.
7. **Entrada defensiva.** Tamanho máximo para toda mensagem, validação de todos os campos, limite de tentativas de pareamento e tempo máximo para concluir a conexão.
8. **Dependências** monitoradas pelo Dependabot, e uma revisão de segurança antes do instalador final.

## Etapas

Cada etapa termina com um .zip gerado pelo GitHub Actions para você testar nos seus PCs. Eu escrevo e compilo o código, mas não consigo rodar captura nem rede de verdade aqui, então os testes de cada etapa dependem de você.

### Etapa 1: Base e segurança

- Estrutura da solução, CI no GitHub Actions (build + testes + .zip).
- Janela principal com tema escuro: lista dos PCs encontrados na rede, com selo "AO VIVO" quando estiverem transmitindo.
- Identidade do dispositivo, descoberta por multicast e conexão por IP manual.
- Conexão TLS com pareamento por código e tela de dispositivos confiáveis.
- Configurações salvas em `%AppData%`.

**Como testar:** nos dois PCs, um aparece na lista do outro. O primeiro contato pede confirmação do código nos dois lados. Depois disso, reconecta sem pedir o código. Um PC removido dos confiáveis volta a pedir o código.

### Etapa 2: Escolha da fonte e vídeo

- Tela "Selecionar fonte" com as abas **Aplicações** e **Telas**, com miniaturas ao vivo.
- Tela de configurações com prévia e as opções do print: predefinição (480p, 720p, 1080p, 1440p, Fonte), resolução, FPS (15, 30, 60), taxa de bits em kbps com botões − e +.
- Captura, conversão na GPU e codificação H.264 por hardware, com fallback por software.
- Servidor de transmissão com uma cópia por espectador e quadro-chave quando alguém entra.
- Janela de quem assiste: decodificação pela GPU, tela cheia e estatísticas (FPS, taxa de bits, atraso).

**Como testar:** transmitir um jogo em 1080p a 60 fps de um PC para o outro. Atraso abaixo de 100 ms no cabo (medido com um cronômetro na tela). Trocar de janela e de monitor funciona.

### Etapa 3: Áudio e espectadores

- Lista de aplicativos com áudio (nome e ícone), modos "Todo o sistema" e "Aplicativos selecionados", com o liga/desliga do print.
- Captura por aplicativo, mixer com volume individual e master, sem capturar o som do próprio app.
- Opus com taxa de bits de áudio configurável (64 a 256 kbps) e reprodução sincronizada no espectador.
- Limite de espectadores (0 = sem limite), lista de quem está assistindo, expulsar e aprovar entrada.

**Como testar:** transmitir só o som do jogo enquanto o Discord toca no mesmo PC: o espectador ouve só o jogo. Voz e imagem continuam sincronizadas depois de 10 minutos. O limite de espectadores barra o excedente.

### Etapa 4: Acabamento

- Reconexão automática se a rede cair. Mudar a qualidade durante a transmissão.
- Tratar janela fechada, minimizada ou redimensionada, troca de resolução do monitor, escala de DPI e notebooks com duas placas de vídeo.
- Ajuste de desempenho e arquivo de log para diagnóstico.
- Instalador Velopack com regra de firewall e atualização automática pelas releases do GitHub.
- Revisão de segurança final.

**Como testar:** instalar pelo .exe nos dois PCs, transmitir por 1 hora, desligar e religar o Wi-Fi no meio, publicar uma versão nova e ver o app se atualizar.

## Riscos e pontos de atenção

- **Wi-Fi:** em Wi-Fi a latência oscila e o TCP pode travar alguns quadros. Se isso incomodar, dá para trocar o transporte de vídeo por UDP com correção de perdas numa etapa futura, sem mudar o resto.
- **Jogos com anti-cheat ou tela cheia exclusiva:** alguns podem não aparecer na captura de janela. A alternativa é capturar a tela inteira.
- **Aviso do SmartScreen:** sem um certificado de assinatura de código pago, o Windows mostra um aviso ao instalar. Para uso pessoal, basta clicar em "Executar assim mesmo".
- **Media Foundation por hardware** varia entre fabricantes de placa de vídeo. Se algum driver der problema, o plano B é o FFmpeg.

## Decisões tomadas durante a implementação

- **Vídeo com FFmpeg em vez de Media Foundation direto.** O FFmpeg (já com NVENC, AMF, QuickSync, Media Foundation e x264) dá uma API só para todos os codificadores e permitiu testar codificação e decodificação de verdade fora do Windows. O custo é o instalador maior (~50 MB).
- **Miniaturas por GDI (PrintWindow/BitBlt) em vez de DWM Thumbnails.** Mais simples dentro de listas WPF e não acende a borda amarela do Windows 10 em todas as janelas. As miniaturas se atualizam a cada 2 segundos.
- **Decodificação por software no espectador.** Suficiente até 1440p na maioria dos PCs; decodificação pela GPU fica como melhoria futura.
- **Sincronia de áudio e vídeo por baixa latência.** Vídeo é mostrado assim que decodifica e o áudio toca com buffer de até 200 ms (o excesso é descartado). Na LAN isso mantém os dois alinhados.
- **Sem atualização automática por enquanto.** O repositório é privado, e baixar releases privadas exigiria guardar um token dentro do app. O instalador do Velopack já está pronto para ligar isso se o repositório (ou só as releases) ficar público.
- **Firewall:** em vez de criar regra no instalador (exigiria administrador), o Windows pergunta na primeira execução e o app avisa se a rede estiver como Pública.
