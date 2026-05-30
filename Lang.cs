using System.Collections.Generic;

namespace AutomaticChiselling
{
    /// <summary>
    /// User-visible string lookup. The mod ships with a fixed pair of languages
    /// (English / Russian). Each <see cref="T"/> call returns the translation
    /// for the language currently selected in <see cref="ModSettings.Language"/>;
    /// missing keys fall back to the English entry, and missing English entries
    /// fall back to the key itself so a typo in calling code is still readable.
    ///
    /// The full mod has hundreds of strings — this table covers the most
    /// player-facing surface (settings tab, placement HUD, browser tabs and
    /// buttons, common toggles). Less-trafficked strings can be added on demand
    /// by appending to the table; the cost of an unmigrated string is just
    /// "stays in English when RU is selected", never a crash.
    /// </summary>
    public static class Lang
    {
        public enum Language
        {
            English,
            Russian
        }

        // English → Russian map. English IS the key — matches the code's natural
        // strings so callers can write `Lang.T("Stop")` without inventing keys.
        private static readonly Dictionary<string, string> RU = new Dictionary<string, string>
        {
            // === HUD ===
            { "Start",                     "Старт" },
            { "Pause",                     "Пауза" },
            { "Stop",                      "Стоп" },
            { "Center: ON",                "Центр: ВКЛ" },
            { "Center: OFF",               "Центр: ВЫКЛ" },
            { "Shift: ON",                 "Сдвиг: ВКЛ" },
            { "Shift: OFF",                "Сдвиг: ВЫКЛ" },
            { "Voxel-shift mode: ON",      "Воксельный сдвиг: ВКЛ" },
            { "Voxel-shift mode: OFF",     "Воксельный сдвиг: ВЫКЛ" },
            { "Carve: ON",                 "В блок: ВКЛ" },
            { "Carve: OFF",                "В блок: ВЫКЛ" },
            { "Carve-in-block mode: ON",   "Резать в блоке: ВКЛ — окружающие блоки сохраняются" },
            { "Carve-in-block mode: OFF",  "Резать в блоке: ВЫКЛ — лишние блоки в области будут сломаны" },
            { "PAUSED",                    "ПАУЗА" },
            { "Ready",                     "Готово" },
            { "Hologram placed — arrows to rotate, LMB to confirm",
                                           "Голограмма установлена — стрелки для поворота, ЛКМ для подтверждения" },
            { "Voxel-shift ON — ←→/↑↓ move, Ctrl+↑↓ depth, LMB confirm",
                                           "Сдвиг ВКЛ — ←→/↑↓ двигают, Ctrl+↑↓ — вглубину, ЛКМ подтверждение" },
            { "Position confirmed — press Start to begin",
                                           "Позиция подтверждена — нажмите Старт" },
            { "Paused — move closer to the model",
                                           "Пауза — подойдите ближе к модели" },
            { "Take a chisel in your hand", "Возьмите долото в руку" },
            { "Need '{0}' in inventory",   "Нужно '{0}' в инвентаре" },
            { "Checking results — pass {0}, {1} voxels to fix",
                                            "Проверка — проход {0}, исправить вокселей: {1}" },
            { "Syncing with server — {0} voxels left",
                                            "Синхронизация с сервером — осталось вокселей: {0}" },
            { "Drop what's in your cursor — conveyor is stuck",
                                            "Сбросьте предмет с курсора — конвейер застрял" },
            { "No model loaded",            "Модель не загружена" },
            { "Centering can't be changed while chiselling",
                                            "Центровку нельзя менять во время долбления" },
            { "Centering: ON",              "Центровка: ВКЛ" },
            { "Centering: OFF",             "Центровка: ВЫКЛ" },
            { "Model already complete — nothing to chisel",
                                            "Модель уже готова — нечего обрабатывать" },

            // === Browser tabs ===
            { "Models",                    "Модели" },
            { "Generators",                "Генераторы" },
            { "Import OBJ",                "Импорт OBJ" },
            { "Settings",                  "Настройки" },
            { "Copy",                      "Копировать" },

            // === Common buttons ===
            { "Load",                      "Загрузить" },
            { "Colors",                    "Цвета" },
            { "Preview",                   "Просмотр" },
            { "Reset",                     "Сброс" },
            { "Inventory",                 "Инвентарь" },
            { "All blocks",                "Все блоки" },
            { "Save",                      "Сохранить" },
            { "Cancel",                    "Отмена" },
            { "Open Folder",               "Открыть папку" },
            { "Clear",                     "Очистить" },
            { "ON",                        "ВКЛ" },
            { "OFF",                       "ВЫКЛ" },

            // === Settings tab ===
            { "Chisel speed",              "Скорость долбления" },
            { "Singleplayer",              "Одиночная игра" },
            { "Multiplayer",               "Мультиплеер" },
            { "  ← active",                "  ← активен" },
            { "  Max ops per tick",        "  Макс. операций за тик" },
            { "  Initial ops per tick",    "  Начальных операций за тик" },
            { "Adaptive speed",            "Адаптивная скорость" },
            { "Reach distance",            "Дистанция взаимодействия" },
            { "Max blocks",                "Макс. блоков" },
            { "Language",                  "Язык" },
            { "English",                   "English" },
            { "Russian",                   "Русский" },
            { "Running in SINGLEPLAYER. Editing values for the SP track below.",
                                           "Одиночный режим. Редактируем значения для одиночной игры." },
            { "Running in MULTIPLAYER. Editing values for the MP track below.",
                                           "Мультиплеер. Редактируем значения для мультиплеера." },
            { "Ops per tick = how many chisel packets the mod sends per tick. Higher = faster, but can lag or desync on a busy server.",
                                           "Операций за тик = сколько пакетов мод отправляет за один игровой тик. Больше = быстрее, но возможны лаги/рассинхрон на нагруженном сервере." },
            { "Max distance (in blocks) from the player to a target chisel block. The conveyor pauses if you walk farther; vanilla picking range is 4.5. Ignored in Creative.",
                                           "Макс. дистанция (в блоках) до целевого блока. Конвейер останавливается, если игрок дальше. Дистанция взаимодействия в Vintage Story = 4.5. Игнорируется в Креативе." },
            { "Changes apply on the next Start / Resume. Current run keeps its speed.",
                                           "Изменения применяются при следующем Старте/Возобновлении. Текущая сессия сохраняет свою скорость." },
            { "Carve mode throttle",       "Замедление режима «В блок»" },
            { "Auto-throttle carve mode",  "Авто-замедление «В блок»" },
            { "\"Carve into block\" mode sends 2× the packets per voxel and is sensitive to drops. Auto-throttle halves the speed to keep results clean. Turn off if your server can handle the full rate.",
                                           "Режим «В блок» отправляет в 2 раза больше пакетов на воксель и чувствителен к их потерям. Авто-замедление снижает скорость вдвое для чистого результата. Отключите, если ваш сервер выдерживает полную скорость." },
            { "• Adaptive ON: speed starts at \"Initial\" and ramps up by 1 every 20 successful ticks until it reaches Max. MP lag halves the rate.",
                                           "• Адаптив ВКЛ: скорость стартует с «Начальная» и увеличивается на 1 каждые 20 успешных тиков до «Макс». Лаги в мультиплеере уменьшают её вдвое." },
            { "• Adaptive OFF: speed stays locked at \"Initial\". Use this for slow servers or when you need a predictable rate.",
                                           "• Адаптив ВЫКЛ: скорость зафиксирована на «Начальная». Полезно для медленных серверов или предсказуемой скорости." },

            // === Material assignment dialog ===
            { "Assign Materials",          "Назначить блоки" },
            { "Auto: from inventory",      "Авто: из инвентаря" },
            { "Auto: from all blocks",     "Авто: из всех блоков" },
            { "Closest atlas-color match per palette slot.",
                                           "Подбор по ближайшему цвету текстуры для каждого слота палитры." },
            { "Auto-pick blocks closest to the model's colours:",
                                           "Авто-подбор блоков по цветам модели:" },
            { "— not assigned —",          "— не назначено —" },
            { "Drag to rotate · preview",  "Тяните мышью — поворот · превью" },

            // === OBJ tab ===
            // Russian translations are kept SHORT here (≤16 chars) so they fit
            // in the labelW=170 column without colliding with the value/button
            // to the right. The English originals can be longer because EN is
            // the laid-out language.
            { "Import .obj → voxel",       "Импорт .obj → воксели" },
            { "File",                      "Файл" },
            { "Resolution (voxels)",       "Разрешение" },
            { "Palette colors",            "Палитра" },
            { "Fill interior",             "Заполнение" },
            { "Flip Y axis",               "Инверсия Y" },
            { "Swap Y ↔ Z axes",           "Обмен Y ↔ Z" },
            { "Center in block",           "Центр в блоке" },
            { "View angle",                "Угол обзора" },
            { "Reset angle",               "Сброс угла" },
            { "Drag inside the preview → rotate camera.",
                                           "Перетащите курсор внутри превью → камера повернётся." },
            { "Drag inside the preview to rotate.",
                                           "Тяните мышью внутри превью — поворот." },
            { "Voxelize · Save",           "Вокселизировать · Сохранить" },
            { "Import mesh → voxel",       "Импорт меша → воксели" },
            { "Import Mesh",               "Импорт меша" },
            { "No .obj/.stl/.ply/.gltf/.glb files found in autochisel/mesh_imports/.",
                                           "В папке autochisel/mesh_imports/ не найдено файлов .obj/.stl/.ply/.gltf/.glb." },
            { "Drop .obj/.stl/.ply/.gltf/.glb into autochisel/mesh_imports/ (.obj also takes .mtl + textures). Colors come from OBJ/glTF materials & textures (any format SkiaSharp decodes) or PLY/glTF per-vertex colors, sampled and quantized to the palette via median-cut. STL is colorless (gray).",
                                           "Положите .obj/.stl/.ply/.gltf/.glb в autochisel/mesh_imports/ (.obj также принимает .mtl + текстуры). Цвета берутся из материалов и текстур OBJ/glTF (любой формат, который декодирует SkiaSharp) либо из повершинных цветов PLY/glTF, сэмплируются и квантуются в палитру через median-cut. STL без цвета (серый)." },

            // === Generators tab ===
            { "Generate · Save",           "Сгенерировать · Сохранить" },
            { "Generate · Save · Load",    "Сгенерировать · Сохранить · Загрузить" },
            { "More online",               "Больше онлайн" },
            { "More generators online",    "Больше генераторов онлайн" },
            { "Browse community-made generator scripts: image filters, QR codes, fonts, custom shapes. Drop the downloaded .cs file into autochisel/scripts/ — it appears in this tab next time you open the browser.",
                                           "Скрипты-генераторы от сообщества: фильтры изображений, QR-коды, шрифты, кастомные формы. Положите скачанный .cs в autochisel/scripts/ — он появится в этой вкладке при следующем открытии." },
            { "Browse online »",           "Открыть в браузере »" },
            { "No script? Generate one with AI",
                                           "Нет скрипта? Сгенерируй через ИИ" },
            { "No coding needed — let an AI write the generator for you:\n1. Click \"Open scripts folder\" and attach README.txt to a chat with Claude, ChatGPT or Gemini.\n2. Click \"Copy AI prompt\", paste it into the chat, and describe the shape you want.\n3. Save the .cs file the AI returns into the scripts folder — it shows up here next time you open this window.",
                                           "Кодить не нужно — пусть генератор напишет ИИ:\n1. Нажмите «Открыть папку scripts» и приложите README.txt к чату с Claude, ChatGPT или Gemini.\n2. Нажмите «Скопировать запрос для ИИ», вставьте его в чат и опишите нужную фигуру.\n3. Сохраните полученный .cs в папку scripts — он появится здесь при следующем открытии этого окна." },
            { "Open scripts folder",       "Открыть папку scripts" },
            { "Copy AI prompt",            "Скопировать запрос для ИИ" },
            { "Copied!",                   "Скопировано!" },
            { "I'm using the \"Automatic Chiselling REBORN\" mod for Vintage Story and need a custom shape generator: a single self-contained C# file with a class implementing IShapeGenerator. I've attached README.txt, which documents the IShapeGenerator interface, ShapeParameter, GeneratedShape, the coordinate system (X=width, Y=up, Z=depth) and full working examples. Please follow it exactly and return ONE .cs file with no extra dependencies. The generator should do the following: [DESCRIBE THE SHAPE YOU WANT HERE].",
                                           "Я использую мод «Automatic Chiselling REBORN» для Vintage Story, и мне нужен генератор фигур: один самодостаточный файл на C# с классом, реализующим IShapeGenerator. Я приложил файл README.txt — в нём описаны интерфейс IShapeGenerator, ShapeParameter, GeneratedShape, система координат (X=ширина, Y=вверх, Z=глубина) и полные рабочие примеры. Строго следуй ему и верни ОДИН .cs файл без лишних зависимостей. Генератор должен делать следующее: [ОПИШИ ЗДЕСЬ НУЖНУЮ ФИГУРУ]." },

            // === Pixel Art tab ===
            { "Pixel Art",                 "Пиксель-арт" },
            { "Pixel art image",           "Картинка (пиксель-арт)" },
            { "Drop a PNG / JPG / BMP / GIF / WebP into autochisel/images/, pick it below, set thickness / backing / alignment, then Generate. Pixels are quantised to the chosen number of colours; transparent pixels become empty space. Use the color-pick buttons to auto-match the palette to in-game blocks before saving.",
                                           "Положите PNG / JPG / BMP / GIF / WebP в autochisel/images/, выберите файл ниже, задайте толщину / подложку / выравнивание и нажмите «Сгенерировать». Пиксели квантуются в выбранное число цветов; прозрачные пиксели становятся пустотой. Кнопки подбора цвета авто-сопоставят палитру с игровыми блоками перед сохранением." },
            { "Image",                     "Картинка" },
            { "Max size",                  "Макс. размер" },
            { "Max colors",                "Макс. цветов" },
            { "Alpha cutoff",              "Альфа-порог" },
            { "Thickness",                 "Толщина" },
            { "Backing",                   "Подложка" },
            { "Alignment",                 "Выравнивание" },
            { "Front",                     "Спереди" },
            { "Center",                    "По центру" },
            { "Back",                      "Сзади" },
            { "(no images — drop one into autochisel/images/)",
                                           "(нет картинок — положите файл в autochisel/images/)" },

            // === Copy tab ===
            { "Copy world → voxel",        "Копировать из мира → воксели" },
            { "Filename",                  "Имя файла" },
            { "Start copy mode",           "Начать копирование" },
            { "(click to edit)",           "(нажмите для редактирования)" },
            { "Filename (without extension)",
                                           "Имя файла (без расширения)" },
            { "Select two world corners with empty hand: 1st RMB = corner A, 2nd RMB = corner B. While the cube is shown, RMB again resets to a new corner A. LMB anywhere on land (or the Save button on the top bar) confirms and saves to autochisel/models/. Only chisel blocks contribute voxels — stairs/slabs/regular blocks become empty space.",
                                           "Выберите два угла области с пустой рукой: 1-я ПКМ = угол A, 2-я ПКМ = угол B. Пока виден куб, повторная ПКМ сбрасывает на новый угол A. ЛКМ по земле (или кнопка Сохранить на верхней панели) подтверждает и сохраняет в autochisel/models/. В воксели идут только чизель-блоки — лестницы/плиты/обычные блоки становятся пустотой." },
            { "Closes this window and arms the in-world selector. A floating bar will appear on top.",
                                           "Закроет это окно и активирует выбор в мире. Сверху появится плавающая панель." },
            // === Status / errors ===
            { "OBJ parse failed: ",        "Не удалось распарсить OBJ: " },
            { "Mesh parse failed: ",       "Не удалось распарсить меш: " },
            { "Voxelization failed.",      "Вокселизация не удалась." },
            { "mesh",                      "сетка" },

            { "RMB: corner 1",             "ПКМ: угол 1" },
            { "RMB: corner 2",             "ПКМ: угол 2" },
            { "no selection yet",          "выделение не задано" },
            { "{0} block(s) selected",     "выделено блоков: {0}" },
        };

        private static Language GetCurrent()
        {
            try { return ModSettings.Instance.Language; }
            catch { return Language.English; }
        }

        /// <summary>
        /// Returns the translated string for the current UI language. The English
        /// source IS the key — this keeps call sites readable (`Lang.T("Stop")`)
        /// and means missing translations fall back to the original English text.
        /// </summary>
        public static string T(string english)
        {
            if (string.IsNullOrEmpty(english)) return english;
            if (GetCurrent() == Language.Russian
                && RU.TryGetValue(english, out var ru)) return ru;
            return english;
        }
    }
}
