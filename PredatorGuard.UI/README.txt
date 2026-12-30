PredatorGuard.UI 1.2.0

Один exe, два режима (два РАЗНЫХ процесса):
  PredatorGuard.UI.exe --agent      фоновый агент: трей, кнопка Predator, уведомления о смене режима, виджет.
                                    Запускается при входе в Windows заданием планировщика "PredatorGuard UI Agent"
                                    (автоперезапуск при сбое раз в минуту). Включается сам при первом запуске.
  PredatorGuard.UI.exe --settings   окно настроек (открывается агентом по кнопке Predator или из трея).
  PredatorGuard.UI.exe              без аргументов: открыть настройки (и запустить агента, если он не работает).

Журнал ошибок: %LocalAppData%\PredatorGuard\ui.log
Настройки хранит демон: %ProgramData%\PredatorGuard\settings.json
Для работы нужен демон PredatorGuard версии 2.5.0 или новее.

Сборка (из папки, где лежат PredatorGuard и PredatorGuard.UI):
  dotnet publish PredatorGuard.UI\PredatorGuard.UI.csproj -c Release -o PredatorGuard.UI\bin\publish
