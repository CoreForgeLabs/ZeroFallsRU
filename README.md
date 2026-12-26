# Zero Falls RU — открытые исходники модификации

Открытые исходники нашей русской локализации для *Wayward Terran Frontier: Zero Falls*. Здесь — только собственный исходный код модификации: низкоуровневый патчер игры и runtime-хук, который переводит отрисовываемый текст и адаптирует интерфейс.

Это **не готовая сборка перевода и не игра**. В репозитории намеренно нет словаря, шрифтов, перерисованных текстур, переведённых игровых файлов, бинарников игры и наших скриптов локализационного конвейера. Готовые архивы распространяются отдельно. Исходники соответствуют ядру готовящейся v1.0 (внутренняя сборка 1.0.20 от 2026-12-26; v1.0 ещё не выпущена).

## Что внутри

| Путь | Назначение |
|---|---|
| `src/ZfPatch/Program.cs` | Консольный патчер `.NET`: меняет IL-инструкции в копиях `WTF.exe`, `MonoGame.Framework.dll` и `WaywardExtensions.dll`, подключая хук и правя точки отрисовки/масштабирования. |
| `src/RuHook/RuText.cs` | Runtime-хук текста: перехват `SpriteBatch.DrawString` и `SpriteFont.MeasureString`, словарная подстановка, склейка фрагментов, форматирование чисел и перевод процедурных заказов, грузов и подсказок рецептов. |
| `src/RuHook/RuUi.cs` | Runtime-правки интерфейса: масштабирование экранов, исправление сэмплирования текстовых атласов и режимов отрисовки. |
| `src/*/*.csproj` | Проекты сборки. |

## Чего здесь нет

- **Нет переводов и ассетов:** словаря `localization_ru.txt`, компактных правил, данных шрифтов и текстур, переводов обучения и журналов. Без них хук не сможет ничего перевести.
- **Нет скриптов перевода:** сборки словаря, извлечения строк, генерации шрифтов/текстур, установки, выпуска и автотестов.
- **Нет тестовых и исследовательских узлов:** синтетического input/draw-сервера `RuTest.cs`, dev-сканера `ZfScan` и внутренних отчётов.
- **Нет бинарников и оригинальных файлов игры:** ни `WTF.exe`, ни `MonoGame.Framework.dll`, ни `WaywardExtensions.dll`, ни сборочных каталогов `bin`/`obj` или архивов. Всё это нужно получить из своей легальной копии игры.

## Сборка

Нужны Windows, [.NET SDK 10](https://dotnet.microsoft.com/download) (для `ZfPatch`, `net10.0`) и доступ к NuGet для восстановления зависимостей. `RuHook` собирается под `.NET Framework 4.7.2`; reference assemblies ставятся пакетом `Microsoft.NETFramework.ReferenceAssemblies`, отдельный SDK Framework не требуется.

1. Получите исходники и перейдите в каталог репозитория.
2. Соберите патчер:

```powershell
dotnet build .\src\ZfPatch\ZfPatch.csproj -c Release
```

3. Для `RuHook` нужна **собственная копия** `MonoGame.Framework.dll` из установленной игры (обычно `…\Zero Falls\MonoGame.Framework.dll`). Скопируйте её в созданный вручную каталог `lib\` либо передайте путь свойством `MonoGameFrameworkPath`:

```powershell
dotnet build .\src\RuHook\RuHook.csproj -c Release -p:MonoGameFrameworkPath="D:\Games\Zero Falls\MonoGame.Framework.dll"
```

Результаты сборки появляются в `src\ZfPatch\bin\Release` и `src\RuHook\bin\Release`. Каталоги `lib`, `bin`, `obj` и локальные артефакты исключены из Git.

Патчер и хук — низкоуровневые инструменты для исследования и модификации вашей копии игры. Мы не рекомендуем применять неизвестные сборки к файлам без резервной копии и не обещаем совместимость с другими версиями игры. Исходники не заменяют готовый перевод и не содержат инструкций по обходу лицензионной защиты.

## Лицензия и правовая область

Собственный исходный код модификации в этом репозитории распространяется по лицензии [MIT](LICENSE). Она **не распространяется** на игру Zero Falls, её файлы, товарные знаки и сторонние библиотеки: `dnlib` и `MonoGame.Framework` принадлежат их правообладателям, в репозиторий не входят и при сборке подключаются из NuGet или вашей копии игры.

Проект неофициальный и не связан с авторами и издателями Zero Falls.

---

**English (short):** source-only release of the ZeroFallsRU mod — the .NET IL patcher (`ZfPatch`) and the runtime text/UI hook (`RuHook`). No game binaries, no MonoGame DLL, no translation data, fonts, textures, tooling, tests, or scripts are included. Build with .NET SDK 10 and your own copy of `MonoGame.Framework.dll`; see the Russian build notes above. Our own source is MIT-licensed; the game and third-party components remain the property of their respective owners.
