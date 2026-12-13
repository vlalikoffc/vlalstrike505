# tools

Инструменты вне сборки. Всё, что ниже, работает без Unity и без сети.

## Данные клиента 5.0.5 (порт сервера, фаза F1)

| файл | что делает |
|---|---|
| `decode505.py` | декодирует `GameSettings.asset` (CryptoInt/CryptoBool/CryptoFloat/CryptoString), `SceneManager.txt` и `nValue.txt` (RC4 `Utils.XOR`) в JSON. Запуск: `python3 tools/decode505.py client build/decoded` |
| `gen_sec6.py` | пишет раздел §6 отчёта о паритете (инвентарь id) из декода и `Levels/Menu.unity`. Запуск: `python3 tools/gen_sec6.py client build/decoded out.md` |
| `gen_parity505.py` | генерирует серверные таблицы (`server/Weapons.g.cs`, `WeaponSkins.g.cs`, `Stickers.g.cs`, `Cases.g.cs`, `PlayerSkins.g.cs`, `GameModes.cs`) и дамп `server.tests/parity/client-505.json`. Запуск: `python3 tools/gen_parity505.py --out-server server --out-dump server.tests/parity/client-505.json` |

Правило: таблицы и дамп руками не правятся — только перегенерацией из ассета.
`CryptoBool` читается как `(hiddenValue ^ cryptoKey) != 32` (как в `CryptoBool.cs` клиента),
пустой список Unity (`Skins: []`) — это пустой список, а не строка из двух символов.
