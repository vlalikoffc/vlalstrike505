# F5.4 поток A — оффлайн-урон (клиент)

Ветка `feat/f54-offline-damage`. Отчёт: `19-f54-A-result.md` (в `.vlal-505-reports` на телефоне).

## Сделано

- A-1/A-2: лог цепочки выстрела `[Shot] fireData` и `[Shot] local damage`. Замер показал:
  камерный гейт не рвётся (`camBox=True`, `gate=True`), NRE на `PhotonNetwork.player.ID` нет.
  Реальная причина «нет урона» — промах (луч в стену/никуда).
- A-3 (`e73e3e35`): локальный урон только при `!NetClient.Instance.IsAuthoritative`
  (`PlayerWeapons.cs:705-712`, `:741-748`); эффекты вне гейта.
- A-4 (`52c9f883`, `a581a512`, текущий коммит): стадия 3 в play-mode обвязке — реальный ввод:
  - зоны курса `Tutorial02..06` проходятся ходьбой/прыжками (`TutorialTrigger.OnTriggerEnter`);
  - к `Tutorial05` — по лестнице через `ClimbSystem` (free-fly), потом вниз и в зону;
  - в `Tutorial06` выстрелы `InputManager.SetButtonDown/Up("Fire")` из зоны по всем трём целям
    (`DamageObject`, trigger-коллайдер): `Target1 -> Target2 -> Target3`, `DeactivedTarget(1/2/3)`;
  - хвост: `Reload` (`Tutorial06_2` → подписка `Tutorial06_3`), ожидание 2.5с таймера
    (`pistolSlot=2`, `SelectedWeapon=Pistol`, `PistolData ID 2 enabled`), `SelectWeapon`
    (`Tutorial06_4` → `TimerManager.In(1f)` → `PlayerPrefs.SetInt("Tutorial",1)`).
  - Никаких телепортов, ручного `SetActive` целей, рефлексии шагов `MainTutorial` нет.

## Прогоны (сервер)

- полный туториал: `PASS Tutorial02..06`, `down=3 localDamage=3`,
  `PASS Tutorial06_2/06_3` (все 5 проверок), `PlayerPrefs Tutorial=1`,
  `passed=60 failed=0 exceptions=0 exit=0`
  (`docs/logs/offline-menu-tutorial-20261215-222341.log`);
- стрельбище 10 выстрелов: `shots requested=10 presses=10 bullets=10 hits=10 deliveries=10 localDamage=10`,
  `passed=80 failed=0 exit=0` (`docs/logs/offline-direct-range-20261215-222530.log`);
- контроль вверх (`AIM=sky`): `hits=0 localDamage=0`, `passed=39 failed=0 exit=0`
  (`docs/logs/offline-direct-range-20261215-222752.log`);
- гейт при `BS505_OFFLINE_FORCE_AUTH=1`: `authoritative=True`, `deliveries=0 localDamage=0`,
  `passed=50 failed=0 exit=0` (`docs/logs/offline-direct-range-20261215-222730.log`);
- `tools/build.sh check`: `error CS` = 0, `BSCHECK android=True win64=True linux64=True backend_standalone=IL2CPP scenes=72`
  (`docs/logs/build-check-20261215-222942.log`).

## Что исправлено в прежнем выводе

- «В аккаунте нет пистолета» — неверно: `AccountManager.GetWeapon(2)=True`, `Weapons.g.cs:367`
  Deagle объявлен как id 2 (не секретный), прогон подтверждает `pistolSlot=2`.
- Причина старого «зависания» — обвязка снимала только первую цель и не доходила до
  `Tutorial06_2/06_3/06_4`; логика `MainTutorial` не менялась.
- `TargetPoint` в обвязке не учитывал trigger-коллайдер мишени и целился в основание на полу;
  теперь берётся центр trigger-бокса (бьётся по `DamageObject`).

## Открыто

- Онлайн-регресс после мержа потока B (B-10) и проверка APK на телефоне — за владельцем.
- Логика обучения, сцены, префабы, тексты, тайминги не менялись.
