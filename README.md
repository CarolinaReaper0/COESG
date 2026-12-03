# COESG

Comandos para Civil 3D 2027 (rede de esgoto por gravidade).

## Comandos

### REDPROFMIN
Ajusta todos os tubos da rede para a profundidade informada em relação à cota da tampa das estruturas.

### REDDECMIN
Garante a declividade mínima dos tubos no sentido montante → jusante, propagando os rebaixamentos necessários pela rede.

### RENUMPV
Renumera estruturas (PV, PVE e TL) a partir da estrutura selecionada, no sentido jusante, preservando o prefixo e alterando apenas a numeração.

Exemplo:

```text
PV - 15 → PV - 1
PV - 20 → PV - 2
PVE - 8 → PVE - 3
TL - 10 → TL - 4
```

### RENUMTUB
Renumera os tubos da rede a partir do tubo selecionado, no sentido montante → jusante.

Formato dos nomes:

```text
NomeDaRede - Número
```

Exemplo:

```text
ESGOTO - 1
ESGOTO - 2
ESGOTO - 3
```

## Requisitos

- Civil 3D 2027
- AutoCAD 2027
- Visual Studio 2022
- .NET 10 SDK

## Como usar

### Compilação

1. Abra a solução no Visual Studio.
2. Compile o projeto (`Ctrl + Shift + B`).
3. Será gerado o arquivo `COESG.dll`.

### Carregamento no Civil 3D

1. Abra o Civil 3D.
2. Execute o comando:

```text
NETLOAD
```

3. Selecione o arquivo:

```text
COESG.dll
```

### Comandos disponíveis

Após o carregamento da DLL, os seguintes comandos estarão disponíveis:

```text
REDPROFMIN
REDDECMIN
RENUMPV
RENUMTUB
```

## Observações

- Sempre teste os comandos em uma cópia do desenho.
- RENUMPV e RENUMTUB verificam conflitos de nomes antes de renumerar.
- REDDECMIN ignora redes com ciclos (anéis) que não possam ser ordenadas no sentido montante → jusante.
