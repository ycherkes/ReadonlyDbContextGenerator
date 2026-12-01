# План виправлень: готовність до DDD-моделей

Дата: 2026-12-01. База: commit `aa9b49c` (v0.2.8).
Джерело: [tests/UnitTests/DddScenarioTests.cs](tests/UnitTests/DddScenarioTests.cs), 27 сценаріїв.
Знахідки цього плану разом з усіма іншими зведено в [REVIEW.md](REVIEW.md) (розділи 2.1–2.2).

## Статус

| Етап | Стан | Сценаріїв проходить |
|---|---|---|
| — (v0.2.8) | — | 7 з 27 |
| 0, 1 (v0.2.9) | **виконано** | 11 з 27; nullability входить у перевірку схеми |
| поза етапами (v0.2.9) | виконано: `= new()` на колекціях, колізії імен, кілька конфігурацій однієї сутності | 12 з 28 (додано #27) |
| 2 (v0.3.0) | **виконано**, разом з R6 | 21 з 28 |
| 3 | не почато | |

Невиконані сценарії перелічені в `DddScenarioTests.KnownIssues` разом із пунктом плану.

Кожен сценарій проби проходить повний цикл:

1. Генерація.
2. Компіляція output.
3. Оригінальний контекст створює схему і пише дані через доменні методи.
4. Readonly-контекст будує модель і читає ці дані.
5. Порівняння схем двох EF-моделей.

Номери сценаріїв нижче (`#05`, `#22`…) — це ключі `Scenarios` у пробі. Пункт плану вважається виконаним, коли його сценарії стають зеленими й з'являються точкові unit-тести.

## Поза планом

Ці обмеження не виправляємо, а лише документуємо в README (етап 0):

| Обмеження | Сценарій | Що написати в README |
|---|---|---|
| `ApplyConfigurationsFromAssembly` у контексті підхоплює згенеровані `ReadOnly*Configuration`, і падає **write-модель**. | #16 | Використовувати явні `ApplyConfiguration(new ...)` або predicate, що відсікає namespace `*.Generated`. |
| Domain в окремій збірці: усі `DbSet` пропускаються з `RDCTX001`. | #17 | Генератор має бачити source сутностей у тому самому проєкті. |

Довгостроковий напрям для #16 (configurations як helpers, а не `IEntityTypeConfiguration<T>`) уже описано в [READONLY_QUERY_MODEL_IMPROVEMENTS.md §7.2](READONLY_QUERY_MODEL_IMPROVEMENTS.md).

---

## Етап 0. Регресійний набір (S) — виконано

Замість `Skip` використано «очікувані падіння»: сценарій із `KnownIssues` мусить падати, а коли він починає проходити, тест червоніє з проханням прибрати запис. На відміну від `Skip`, так набір сам помічає виправлення.

1. Перетворити пробу на постійний тест: кожен сценарій, що зараз падає, отримує запис у `KnownIssues` з номером пункту. Пункти розблоковують сценарії по одному.
2. #16 і #17 позначити як `won't fix: documented limitation`.
3. Додати до README розділ «Обмеження» (таблиця вище) і розділ «DDD-моделі» зі списком підтримуваних форм, який оновлюватиметься після кожного етапу.
4. Прибрати з проби залежність від `%TEMP%`. Звіт має йти тільки через `ITestOutputHelper`.

CI лишається зеленим, а прогрес видно за кількістю skip.

---

## Етап 1. Дешеві багфікси, v0.2.9 — виконано

Додатково до запланованого:

- Вкладені namespace-блоки (`namespace A { namespace B { … } }`) тепер дають повне ім'я `A.B` (раніше бралося лише `B`).
- `#nullable` директиви більше не копіюються разом з usings у середину згенерованого файлу.

Висновок для README щодо #16 змінено: predicate в `ApplyConfigurationsFromAssembly` не рятує, бо readonly-контекст копіює той самий виклик і застосовує оригінальні конфігурації. Робочий варіант лише один: явні `ApplyConfiguration(new …)`.

### 1.1 Падіння генератора на конструкторі `DbContext` (S, критично)

- **Симптом:** `public ShopContext(DbContextOptions<ShopContext> o) : base(o)` дає `RDCTX002` (Error), і збірка падає. Те саме з будь-яким конструктором, що має параметри. Сценарій #20.
- **Причина:** [CodeGenerator.cs:816](src/ReadonlyDbContextGenerator/CodeGenerator.cs:816). `VisitConstructorDeclaration` спершу робить `node.WithIdentifier(...)`, а потім `base.Visit…(node)`. Діти нового вузла вже не належать дереву, і `model.GetSymbolInfo` кидає `ArgumentException`. Регресія з #17, коли перейшли з імен на семантичну модель.
- **Виправлення:** спочатку `base.VisitConstructorDeclaration(node)` на оригінальному вузлі, потім `WithIdentifier` на результаті.
- **Аудит:** пройти всі rewriters на шаблон «змінити вузол, потім візитити дітей» (`grep "node = node.With"`).
- **Тести:**
  - Контекст із класичним конструктором `DbContextOptions<T>`.
  - Контекст із конструктором з негенеричним `DbContextOptions`.
  - Runtime-варіант `GeneratedContextIntegrationTests` з класичним конструктором.

### 1.2 `IReadOnlyCollection<T>` не розпізнається як колекція (S)

- **Симптом:** дочірня сутність агрегату не генерується. Readonly-модель мапить мутабельний `OrderLine`, тож доменна поведінка «протікає» в query-шлях. Сценарії #05, #06.
- **Причина:** [SymbolHelper.cs:19](src/ReadonlyDbContextGenerator/Helpers/SymbolHelper.cs:19). У явному списку немає `IReadOnlyCollection`. Запасна гілка порівнює `SpecialType` у сконструйованого `IEnumerable<T>`, де це значення завжди `None`.
- **Виправлення:**
  - Запасна гілка: `i.OriginalDefinition.SpecialType == System_Collections_Generic_IEnumerable_T`.
  - Вимагати рівно один type argument, щоб `Dictionary<K,V>` не став колекцією `K`.
  - Явно додати `IReadOnlyCollection`, `ISet`, `IReadOnlySet`, `HashSet`.
- **Breaking:** властивості `IReadOnlyCollection<Entity>`, які раніше лишались оригінального типу, тепер стануть `IReadOnlyCollection<ReadOnlyEntity>`. Зазначити це в CHANGELOG.
- **Тести:** #05 і #06 стають зеленими, якщо їх не блокує 3.3. Unit-тести на кожен тип колекції і на `Dictionary`.

### 1.3 Namespace-scoped `using` губляться в конфігураціях і сутностях (S)

- **Симптом:** `namespace X { using Shop.Domain; class OrderConfiguration … }` дає CS0246 у згенерованій конфігурації. Сценарій #21.
- **Причина:**
  - `ModifyEntityConfigSyntax` ([CodeGenerator.cs:1102](src/ReadonlyDbContextGenerator/CodeGenerator.cs:1102)) бере лише usings compilation unit через `CombineUsings`.
  - У v0.2.8 це виправили тільки для partial-контекстів (`GenerateDbContextPartSyntax` + `QualifyUsingDirective`).
  - `ModifyEntitySyntax` має ту саму ваду.
- **Виправлення:** винести логіку з `GenerateDbContextPartSyntax` у спільний helper (namespace usings → `QualifyUsingDirective` → `NamespaceDeclaration.WithUsings`) і застосувати для конфігурацій і сутностей.
- **Тести:** #21, плюс сутність із namespace-scoped alias.

### 1.4 Згенеровані файли втрачають nullable-контекст (S)

- **Симптом:**
  - `ComplexProperty` падає з помилкою «configuring as optional is not supported» (#25).
  - У всіх сценаріях `NOT NULL` рядки в readonly-моделі стають `NULL`, тобто моделі розходяться.
- **Причина:** Roslyn вважає згенерований код nullable-disabled, якщо в ньому немає директиви. EF читає nullability з метаданих.
- **Виправлення:** перед namespace кожного файлу сутності (і контексту) emit-ити `#nullable enable annotations`, якщо `semanticModel.GetNullableContext(decl.SpanStart)` має `AnnotationsEnabled`. Саме `annotations` дає метадані без нових warnings у згенерованому коді.
- **Тести:** #25 зелений. Parity-перевірка проби включає nullability як помилку, а не warning.

---

## Етап 2. Політика перенесення members сутності, v0.3.0 — виконано

Відхилення від плану:

- Тіла **setter-ів** також є точками старту досяжності: інакше EF, який матеріалізує через setter, втратив би значення. Видаляються лише виклики методів, що змінюють властивості.
- Конструктор із параметрами **не замінюється** прямими присвоєннями. Він зберігає свої statements без викликів неперенесених методів. Присвоєння додається лише для параметра, який використовувала видалена інструкція, якщо EF прив'язує його до властивості, ніщо інше її не присвоює і `base(...)`/`this(...)` цей параметр не отримує. Так зберігаються guard-и й обчислення в конструкторі, і не перезаписуються значення базового конструктора.
- Контексти й конфігурації теж точки старту: `OrderStatus.FromValue` у `HasConversion` переноситься. Через це smart enum зі статичною фабрикою (#15) запрацював без пункту 3.1.

До етапу також входить **R6** з [REVIEW.md](REVIEW.md): скопійовані namespace-scoped usings мають пріоритет над типами власного namespace сутності, і тип властивості може мовчки змінитися. Виправлення: alias для конфліктних типів у згенерованому блоці (`using Token = global::Sample.Domain.Token;`); для generic-типів потрібна кваліфікація посилань. Тест уже є, зараз він пропущений: `TypesOfTheEntityNamespaceTakePrecedenceOverNamespaceScopedImports`.

Зараз `ModifyEntitySyntax` ([CodeGenerator.cs:284](src/ReadonlyDbContextGenerator/CodeGenerator.cs:284)):

- переписує поля й властивості;
- видаляє всі методи;
- конструктори лише перейменовує;
- оператори та base list з generic-аргументами не чіпає.

Принцип нової політики: **readonly-сутність є носієм даних**. Інваріанти живуть на write-стороні, бо дані в БД уже валідні. Члени, що лишаються, мусять компілюватися, а EF має матеріалізувати їх так само, як оригінал.

### 2.1 Конструктори (M)

Сценарії #03, #08, #09, #11, #15, #18, #19.

1. Переписувати типи параметрів і тіла через `PropertyInitializerRewriter`. Зараз у тіло потрапляє `Address address`, а присвоюється у `ReadOnlyAddress`, звідси CS0029.
2. **Тіло конструктора з параметрами** замінювати прямими присвоєннями `Member = param;`. Кожен параметр зіставляється з property або field за правилами EF constructor binding: ім'я без урахування регістру, `_x`, `m_x`.
   - Якщо хоч один параметр не зіставляється, конструктор не переноситься. EF його однаково не використає.
   - Чому не «викинути лише невідомі виклики»: EF може вибрати конструктор `Order(string number)` для матеріалізації. Якщо прибрати з нього `SetNumber(number)`, `Number` мовчки залишиться порожнім.
3. **Конструктор без параметрів** залишає тіло. Statements, що звертаються до неперенесених members, вилучаються на рівні statement.
4. Positional records лишаються як є, бо їхні параметри є властивостями.
5. Якщо після перенесення не лишилось жодного конструктора, C# згенерує конструктор без параметрів. Для EF цього достатньо.

**Тести:** EF обирає перенесений конструктор і дані збігаються, зокрема для get-only properties (#02). Окремо: конструктор з guard-ом і `AddDomainEvent`.

### 2.2 Методи: переносити досяжні, а не всі або жодного (M)

Сценарії #04, #10, #19.

1. Корені досяжності:
   - accessors властивостей і field initializers, що лишаються;
   - оператори;
   - перенесені statements конструкторів;
   - overrides `Equals`, `GetHashCode`, `ToString`. Семантика рівності value object потрібна й на read-стороні.
2. Транзитивне замикання через `SemanticModel`. Для виклику `virtual` чи `abstract` методу (наприклад, `GetEqualityComponents`) переносяться також усі його overrides у згенерованих типах.
3. Перенесені методи переписуються тим самим rewriter.
4. Якщо досяжний метод присвоює member, який став `init`, це CS8852. Тоді метод не переноситься, залежний member вилучається, і генератор видає diagnostic `RDCTX003` з назвою member і причиною.
5. Оператори переносяться з переписаними типами параметрів і повернення. Зараз `operator ==(ValueObject, ValueObject)` у `ReadOnlyValueObject` дає CS0563.

**Тести:** #04, #10. Value object з `GetEqualityComponents` і `==`. Перевірка, що `public void Submit()` та інша поведінка **не** переноситься.

### 2.3 Generic-бази `Entity<TId>` (S/M)

Сценарій #12.

- **Причина:** base list будується з `GetReadonlyTypeName(typeInfo.Type)`, тобто з імені без type arguments. Крім того, `TypeReferenceRewriter.VisitGenericName` переписує лише аргументи, а не саме generic-ім'я.
- **Виправлення:**
  - Base type будувати через `TypeReferenceRewriter.Visit(type.Type)`.
  - `VisitGenericName` має перейменовувати identifier, якщо `OriginalDefinition` є в мапі, і переписувати аргументи.
  - Це ж виправляє посилання на generic-сутності в контекстах і конфігураціях.
- **Тести:** #12, а також `AggregateRoot<TId> : Entity<TId>` (два рівні generic-бази).

#19 (реалістичний агрегат у стилі eShop) — це інтеграційний критерій етапу 2.

---

## Етап 3. EF-семантика: що є сутністю і як вона називається в БД, v0.3.x–0.4.0

Цей етап — DDD-зріз пунктів P0 з [READONLY_QUERY_MODEL_IMPROVEMENTS.md §5–6](READONLY_QUERY_MODEL_IMPROVEMENTS.md). Реалізуємо мінімум, потрібний для DDD-сценаріїв, у порядку залежностей.

### 3.1 Класифікація: converted scalar та ignored member (M)

Сценарії #15, #26, частково #12 і #19.

Зараз будь-який reference type із source вважається сутністю ([CodeGenerator.cs:532](src/ReadonlyDbContextGenerator/CodeGenerator.cs:532)). Через це:

- strongly-typed ID у вигляді `record` класу і smart enum отримують twin `ReadOnlyX`;
- класи `ValueConverter<X, …>` і виклики `X.FromValue` у конфігураціях перестають збігатися з типом property.

**ConvertedScalar** (тип лишається оригінальним, twin не генерується), якщо `T`:

- є `TModel` у будь-якого `ValueConverter<TModel, TProvider>` у компіляції; або
- є типом property, для якої викликано `HasConversion`; або
- фігурує в `Properties<T>()` у `ConfigureConventions`.

Такі типи зазвичай уже імутабельні, тож twin не потрібен.

**Ignored:** якщо член позначено `[NotMapped]` або `Ignore(x => x.M)`, його тип і element type не стають кандидатами в сутності. Члени `DomainEvents` / `IDomainEvent` більше не породжують `ReadOnlyIDomainEvent`.

Опційно: маркерні інтерфейси без members (`IAggregateRoot`) не копіювати у base list.

**Тести:** #15, #26. ID у вигляді `record` з converter-класом і з inline `HasConversion`. Smart enum.

### 3.2 Discovery з Fluent API: TPH та сутності без навігацій (M)

Сценарій #14.

- **Причина:** похідні типи TPH, на які посилаються лише `HasValue<CardPayment>`, не генеруються.
- **Виправлення:** узагальнити `ExtractOwnedEntityInfos` до збору generic type arguments усіх EF Fluent API викликів (`Entity<T>`, `HasValue<T>`, `HasBaseType<T>`, `HasOne<T>`, `HasMany<T>`, `OwnsOne/OwnsMany<T>`…).
  - Сканувати і контекст, і конфігурації. Зараз сканується тільки клас контексту.
  - Не-generic форми (`HasValue(typeof(X), …)`) брати через `typeof`.
  - Типи, класифіковані в 3.1 як scalar, пропускати.
- **Тести:** #14 з перевіркою discriminator. Похідний тип, на який посилається лише конфігурація.

### 3.3 Збереження store identity (L)

Сценарій #22. Також discriminator з #14.

- **Симптом:** конвенційні імена EF похідні від CLR-імені, тому `ReadOnly*` їх змінює:
  - таблиця сутності без `DbSet` стає `ReadOnlyOrderLine`, і запит падає з «no such table»;
  - default discriminator values стають `ReadOnlyCardPayment`;
  - shadow FK без навігації (`HasOne<Customer>().WithMany()` без явного FK) отримує ім'я `ReadOnlyCustomerId`;
  - змінюються імена join-таблиць many-to-many.
- **Виправлення:** згенерувати для кожного readonly-контексту `IModelFinalizingConvention` і статичну мапу `ReadOnlyType → original short name`. Для кожного entity type, у якого назву **не задано явно** (`Get…ConfigurationSource()` є `null` або `Convention`), конвенція:
  1. повертає table name, якщо поточна назва дорівнює конвенційній readonly-назві;
  2. повертає default discriminator value;
  3. повертає імена shadow FK і join entity / table.
- **Підключення:** через `ConfigureConventions`. Якщо користувач уже перевизначив `ConfigureConventions` і цей метод копіюється, додати рядок у його тіло, інакше згенерувати override.
- **Сумісність:** `Conventions.Add` з'явився в EF Core 7. Генерувати конвенцію лише тоді, коли в компіляції є відповідні symbols, а для старших версій видавати diagnostic-попередження.
- Чому конвенція, а не `ToTable(...)` у `OnModelCreating`: вона виконується після всіх конфігурацій, не перетирає явний mapping і не перетворює owned type на звичайну сутність.
- **Тести:**
  - #22.
  - TPH без явних discriminator values.
  - `HasOne<T>().WithMany()` без FK.
  - Implicit many-to-many.
  - Parity-перевірка проби для кожного з них. Для обох моделей використовується `GetColumnName(StoreObjectIdentifier)`.

---

## Порядок, оцінки, версії

| Етап | Пункти | Розмір | Версія | Breaking |
|---|---|---|---|---|
| 0 | регресійний набір, README | S | без релізу | ні |
| 1 | 1.1, 1.2, 1.3, 1.4 | S × 4 | 0.2.9 | 1.2: тип колекційних властивостей |
| 2 | 2.1, 2.2, 2.3 | M, M, S/M | 0.3.0 | Згенеровані типи отримують нові members, конструктори змінюють тіла |
| 3 | 3.1 → 3.2 → 3.3 | M, M, L | 0.3.x / 0.4.0 | 3.1: `ReadOnlyCustomerId` → `CustomerId` (раніше ці сценарії й так не працювали в runtime) |

Етапи послідовні: усі пункти міняють `CodeGenerator.cs`, тож паралельна робота дасть конфлікти. Пункти всередині етапу 1 незалежні, але дрібні, тому їх простіше робити одним PR. 3.2 і 3.3 спираються на класифікацію з 3.1.

## Критерій «готово для DDD»

- Зелені всі сценарії проби, крім #16 і #17.
- Реалістичний агрегат (#19) проходить parity-перевірку схеми, включно з nullability.
- README містить розділ із підтримуваними DDD-формами та відомими обмеженнями.
