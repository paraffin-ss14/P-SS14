# Space Station 14 с P-Робаст тулбокс V4

[Базовая SS14](https://github.com/space-wizards/space-station-14/commit/18dc4e6fcb98a0a516689f82f49cdce027152806) использует подмодуль [P-RobustToolbox 3768e8a5](https://github.com/paraffin-ss14/P-RobustToolbox/commit/3768e8a54351706c05981b4482809a3800ce9c9d). Ветка `p-robust-v4` фиксирует эту версию в Git. Исходники игрового контента и карты остались штатными.

## Локальный запуск на Windows

1. Запустите [Start-P-Server.cmd](Start-P-Server.cmd). Для первой сборки нужны Git и .NET SDK 10. Если сервер уже собран, скрипт использует файлы в `bin/Content.Server`.
2. Дождитесь сообщения `Server Version 300.0.0.0 -> Ready`. В этом профиле автоматически начинается раунд Sandbox на Saltern. Состояние доступно по адресу <http://127.0.0.1:12142/status>.
3. В консоли сервера выполните `physics3d stats`. Ответ `enabled=True` подтверждает работу модуля. До создания 3D-тел счётчики `maps` и `bodies` равны нулю.
4. Для штатной остановки введите `shutdown`.

[Профиль запуска](p-robust.local.toml) привязывает игру и HTTP к 127.0.0.1, отключает UPnP и рекламу в хабе. Пустая станция продолжает симуляцию. Обычный `runserver.bat` не передаёт этот профиль. Это серверная сборка. Для игры с графикой потребуется совместимый клиент с тем же игровым контентом.

## Проверка падения между палубами

Команда `lsmap` показывает ID карт. Если Saltern имеет номер 1, можно проверить падение в свободной области карты.

```text
physics3d ship 1 320 320 0 6 6 3 fixed
physics3d ball 1 322.5 322.5 8
```

Запишите оба номера после `Created`. Через две секунды выполните следующие команды, заменив `BALL` номером шара и `SHIP` номером корпуса.

```text
physics3d inspect BALL
physics3d tile SHIP 2 2 2 empty
```

Ещё через две секунды повторите `physics3d inspect BALL`. При стандартной гравитации центр шара опустится с 6,25 до 3,25 м. Тестовые тела создаются без спрайтов. Подробнее о [командах и границах интеграции](RobustToolbox/docs/Physics3D.ru.md). Штатные предметы и тайлы станции сохраняют исходную 2D-физику.

## Пересборка сервера

Выполните из корня SS14 после изменения исходников.

```powershell
git submodule sync --recursive
git submodule update --init --recursive
dotnet build Content.Server/Content.Server.csproj -c Release -m:3 -p:RobustILLink=false
```

После сборки снова запустите `Start-P-Server.cmd`.
