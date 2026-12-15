# F5.4 поток A — оффлайн-урон (клиент)

Ветка `feat/f54-offline-damage`. Отчёт: `19-f54-A-result.md` (в `.vlal-505-reports` на телефоне).

## Сделано

- A-1/A-2: лог цепочки выстрела `[Shot] fireData` и `[Shot] local damage`. Замер показал:
  камерный гейт не рвётся (`camBox=True`, `gate=True`), NRE на `PhotonNetwork.player.ID` нет.
  Реальная причина «нет урона» — промах (луч в стену/никуда).
- A-3 (`e73e3e35`): локальный урон только при `!NetClient.Instance.IsAuthoritative`
  (`PlayerWeapons.cs:705-712`, `:741-748`); эффекты вне гейта.
- A-4 (`52c9f883`, `a581a512`): стадия 3 в play-mode обвязке — выстрелы через
  `InputManager.SetButtonDown/Up("Fire")` по активным мишеням стрельбища и туториала.
  Проверка стойки в туториале теперь требует, чтобы луч реально попадал в мишень.

## Прогоны (сервер)

- стрельбище 10 выстрелов: `bullets=10 hits=10 deliveries=10 localDamage=10`, `passed=77 failed=0 exit=0`
  (`docs/logs/offline-direct-range-20261215-214553.log`);
- туториал: цель снята `DamageCallback`, шаг сдвинут, `passed=38 failed=0 exit=0`
  (`docs/logs/offline-menu-tutorial-20261215-214445.log`);
- контроль вверх: `hits=0 localDamage=0`, `passed=37 failed=0`;
- гейт при `authoritative=True`: `localDamage=0`, `passed=47 failed=0`;
- `tools/build.sh check`: `error CS` = 0, `BSCHECK android=True win64=True linux64=True`.

## Открыто

- Пистолетный шаг туториала в оффлайне: аккаунт без пистолета (`pistolSlot=0`), шаг остаётся
  на перезарядке. Правка была бы в сцене/менеджере активации (A2.3) — не трогали, нужно решение.
