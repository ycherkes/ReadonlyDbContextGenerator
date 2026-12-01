# Покращення ReadonlyDbContextGenerator для декларативного CQRS

Дата: 2026-11-22. База аналізу: commit `aa9b49cf3d9f8b0391669ca793d7c2afdea0a7cc`, версія пакета `0.2.8`.

## 1. Вимога, яку зберігаємо

`ReadOnly` у цьому проєкті позначає **призначення типу та шляху виконання в застосунку**:

- `Order` використовується у command-шляху.
- `ReadOnlyOrder` використовується у query-шляху.
- Назва readonly-типу передає намір у сигнатурах, колекціях, навігаціях та результатах запитів, навіть коли контекст уже не видно.
- `ReadOnlyOrder.Customer` має тип `ReadOnlyCustomer`.
- `ReadOnlyOrder.Lines` містить `ReadOnlyOrderLine`.
- Звичайні EF Core `Include`, `ThenInclude`, LINQ та async execution повинні залишитися доступними.

**Рекомендація: зберегти окремі readonly entities та readonly DbContext. Основне покращення — забезпечити відповідність їхнього відображення у БД оригінальній моделі.**

Фасад, який повертає оригінальний `Order`, втрачає важливу частину цього контракту. Проєкція в DTO змінює роботу з навігаціями. Обидва підходи можуть бути доречні в інших задачах, але не є запропонованою заміною цього генератора.

Повна незмінність графа об'єктів і блокування всіх можливих способів запису не є головною метою. Наявні `init`, query-інтерфейс і заборона `SaveChanges` залишаються корисними підказками та захистом від випадкової помилки.

## 2. Що перевірено зараз

Переглянуто генератор, discovery, rewriters, конфігурації проєктів, тести, CI, README, CHANGELOG та попередні огляди. Семантичний пошук повідомив про відсутній індекс; аналіз виконано прямим читанням файлів.

Виконано:

```powershell
dotnet test ReadonlyDbContextGenerator.sln --no-restore --verbosity minimal
```

Результат: **31 passed, 0 failed, 0 skipped**. Поточний тестовий проєкт використовує `net8.0` та `Microsoft.EntityFrameworkCore.Sqlite 9.0.0`.

Цей документ містить пропозиції. Нові проблемні сценарії нижче визначено аналізом коду; для них у межах підготовки документа не додавалися й не запускалися окремі regression-тести. Проходження наявного набору не доводить підтримку цих сценаріїв.

У поточній версії вже є:

- Заборона всіх чотирьох overloads `SaveChanges/SaveChangesAsync`.
- Обробка випадку без контексту та виявлення непрямого успадкування `DbContext`.
- Symbol-based type mapping і обробка частини колізій entity names.
- Підтримка partial declarations та низки initializer/accessor shapes.
- Виправлення nullable/qualified `DbSet`, keyword identifiers та interface initializers.
- Спільний список queryable sets для інтерфейсу та його реалізації.
- Compilation-checking harness.
- SQLite runtime smoke-тест.
- CI для Windows і Linux з build/test/pack.

Ці пункти не потрібно повторно ставити як невиконані завдання зі старих оглядів. Зокрема, цей план враховує зауваження до попередніх рекомендацій. Зведений список знахідок і їхній поточний стан: [REVIEW.md](REVIEW.md).

## 3. Основні проблеми та пріоритети

Позначення: **P0** — ризик неправильної EF-моделі або query-поведінки; **P1** — надійність генерації та API; **P2** — швидкість і зручність.

| Пріоритет | Поточне спостереження | Пропоноване покращення |
|---|---|---|
| P0 | Runtime-тест створює схему через readonly-контекст. Він не перевіряє, що readonly-модель читає схему оригінального контексту. | Створювати й наповнювати тестову БД оригінальним контекстом, читати readonly-контекстом. Додати model parity checks. |
| P0 | Перейменування CLR-типу може змінювати EF conventions: таблиці без `DbSet`, keys, discriminator values, implicit join mappings. | Зберігати оригінальні store identities явно; перевіряти відповідність на реальній EF-моделі. |
| P0 | Конфігурації групуються за entity type, після чого залишається перша. | Зберігати всі configuration types та порядок їх фактичного застосування до конкретного контексту. |
| P0 | Генеровані configuration classes також реалізують `IEntityTypeConfiguration<T>` і потрапляють у ту саму assembly. | Ізолювати їх від автоматичного сканування оригінального контексту; викликати generated mapping helpers явно. |
| P0 | Визначення «entity» допускає майже будь-який reference type із доступним source. | Розділити entity navigation, owned/complex value, converted scalar і немаплений member. |
| P1 | Контекст і entities переносяться через syntax rewriting; частина bodies зберігається, частина методів видаляється. | Побудувати явну модель генерації та політику перенесення members; діагностувати нерозв'язані залежності. |
| P1 | Частина обходів бере лише declared members або першу declaration. | Однаково обробляти inherited members і всі partial parts для кореневих та знайдених через навігації типів. |
| P1 | Загальний namespace і деякі імена залежать від набору знайдених типів. | Ввести стабільну naming policy з окремою міграцією публічних імен. |
| P2 | Compilation і symbols доходять до загального output model. | Після semantic analysis будувати equatable model з релевантними залежностями кожного контексту. |
| P2 | Декларативний контракт переважно виражений назвами й формою API. | Додати origin metadata, XML documentation і необов'язковий analyzer для помилок використання. |

Прив'язка до поточної реалізації:

- [GeneratedContextIntegrationTests.cs](tests/UnitTests/GeneratedContextIntegrationTests.cs:20): `EnsureCreatedAsync` викликається на generated context.
- [ReadOnlyDbContextGenerator.cs](src/ReadonlyDbContextGenerator/ReadOnlyDbContextGenerator.cs:66): `GroupBy(x => x.EntityType).Select(g => g.First())`.
- [CodeGenerator.cs](src/ReadonlyDbContextGenerator/CodeGenerator.cs:1102): `ModifyEntityConfigSyntax` переносить configuration declaration з переписаними type references.
- [CodeGenerator.cs](src/ReadonlyDbContextGenerator/CodeGenerator.cs:532): `IsEntityType` приймає наявність source syntax як підставу для класифікації.
- [CodeGenerator.cs](src/ReadonlyDbContextGenerator/CodeGenerator.cs:284): `ModifyEntitySyntax` змінює members, видаляє methods, окремо перейменовує constructors.
- [CodeGenerator.cs](src/ReadonlyDbContextGenerator/CodeGenerator.cs:261): додаткові entities проходять іншу гілку emission, ніж початкові partial entities.
- [ReadOnlyDbContextGenerator.cs](src/ReadonlyDbContextGenerator/ReadOnlyDbContextGenerator.cs:127): кореневі sets беруться через `typeSymbol.GetMembers()`.
- [CodeGenerator.cs](src/ReadonlyDbContextGenerator/CodeGenerator.cs:181): `GetCommonRootNamespace`.
- [CodeGenerator.cs](src/ReadonlyDbContextGenerator/CodeGenerator.cs:143): naming map для entities; context/configuration names реєструються окремо.
- [ReadOnlyDbContextGenerator.cs](src/ReadonlyDbContextGenerator/ReadOnlyDbContextGenerator.cs:24) і [AggregatedInfo.cs](src/ReadonlyDbContextGenerator/Model/AggregatedInfo.cs:6): залежність від compilation у загальному pipeline.

## 4. Цільова форма API

Зовнішній query API залишається звичайним EF API над окремими readonly-типами:

```csharp
public partial interface IReadOnlySalesDbContext
{
    IQueryable<ReadOnlyOrder> Orders { get; }
}

public partial class ReadOnlyOrder
{
    private readonly List<ReadOnlyOrderLine> _lines = new();

    public int Id { get; init; }
    public int? CustomerId { get; init; }
    public ReadOnlyCustomer? Customer { get; init; }

    public IReadOnlyCollection<ReadOnlyOrderLine> Lines => _lines;
}

public partial class ReadOnlyOrderLine
{
    public int Id { get; init; }
    public int OrderId { get; init; }
    public int ProductId { get; init; }
    public decimal Quantity { get; init; }

    public ReadOnlyOrder Order { get; init; } = null!;
    public ReadOnlyProduct Product { get; init; } = null!;
}
```

Це ескіз генерованого API, не новий код, уже доданий до генератора. `ReadOnlyCustomer` і `ReadOnlyProduct` генеруються за тими самими правилами.

Використання:

```csharp
public async Task<IReadOnlyList<ReadOnlyOrder>> LoadOrdersAsync(
    IReadOnlySalesDbContext db,
    CancellationToken cancellationToken)
{
    return await db.Orders
        .Include(order => order.Customer)
        .Include(order => order.Lines)
            .ThenInclude(line => line.Product)
        .OrderBy(order => order.Id)
        .Take(100)
        .ToListAsync(cancellationToken);
}
```

ReadOnly-типи повинні бути зареєстрованими entity types readonly-контексту. Зв'язки між ними відображаються на ті самі дані, що й у вихідній моделі. Саме це дозволяє залишити стандартні `Include/ThenInclude`; власний LINQ provider для такого API не потрібний. [EF Core eager loading](https://learn.microsoft.com/en-us/ef/core/querying/related-data/eager)

Зворотні навігації, наприклад `Order → Lines → Order`, тут допустимі. Генератор зупиняє повторний обхід типів через visited set, але не обрізає сам EF-граф до довільної глибини. Це відрізняється від рекурсивного створення DTO-проєкції.

## 5. P0: зробити відповідність EF-моделей перевірюваною

### 5.1. Перейменування типів не повинно перейменовувати дані

Приклад, який має бути regression fixture:

```csharp
public class Category
{
    public int CategoryId { get; set; }
}

public class Product
{
    public int Id { get; set; }
    public int CategoryId { get; set; }
    public Category Category { get; set; } = null!;
}

// У вихідному контексті є DbSet<Product>, але немає DbSet<Category>.
```

У вихідній моделі `Category` може бути знайдена через навігацію. За conventions таблиця без відповідного `DbSet` отримує ім'я CLR-типу, а `CategoryId` може бути ключем завдяки імені типу. Перейменування на `ReadOnlyCategory` змінює ці вихідні умови. [Entity discovery і table names](https://learn.microsoft.com/en-us/ef/core/modeling/entity-types), [key conventions](https://learn.microsoft.com/en-us/ef/core/modeling/keys)

Для цього конкретного fixture readonly-мапінг має явно зберегти:

```csharp
modelBuilder.Entity<ReadOnlyCategory>()
    .ToTable("Category");

modelBuilder.Entity<ReadOnlyCategory>()
    .HasKey(category => category.CategoryId);
```

Ці значення мають походити з відомого оригінального mapping, а не з універсального припущення «назва класу дорівнює назві таблиці».

Окремо зафіксувати:

- schema, tables/views і column names;
- PK, alternate keys, FK та їхній порядок;
- shadow properties, які беруть участь у запитах;
- required/optional relationships, inverse navigations, ownership;
- original discriminator values для TPH;
- join table, keys і column names для many-to-many;
- owned/table-splitting mapping, якщо сценарій оголошено підтримуваним.

Для TPH та implicit many-to-many недостатньо переписати лише generic type arguments. Їхні store identities потрібно перевіряти окремими сценаріями. [Inheritance](https://learn.microsoft.com/en-us/ef/core/modeling/inheritance), [many-to-many](https://learn.microsoft.com/en-us/ef/core/modeling/relationships/many-to-many)

### 5.2. Два рівні перевірки замість обіцянки повністю зрозуміти EF під час компіляції

Roslyn має symbols і syntax, але не готову EF-модель після виконання всього `OnModelCreating`, provider conventions та конфігурацій застосунку.

Рекомендований поділ:

1. **Source generator:** підтримує визначений набір декларацій, attributes і Fluent API shapes; переписує їх семантично та створює origin map.
2. **Integration validator:** отримує оригінальний і readonly contexts, побудовані з однаковим provider та відповідними runtime settings; перевіряє фактичні EF models і результати запитів.

Не запускати довільний DbContext або application startup всередині Roslyn generator. Перевірка runtime model належить окремому тесту чи явно запущеному design-time інструменту.

Якщо store mapping неможливо надійно відновити в підтримуваному compile-time subset:

- запропонувати явний mapping у вихідній моделі;
- або згодом додати явний manifest з design-time exporter як `AdditionalFile`;
- для виявленого непідтримуваного конструкта видати diagnostic із точним місцем і способом виправлення.

Manifest є окремим майбутнім розширенням. Його потрібно версіонувати й перевіряти на застарілість; він не повинен створювати прихований цикл «згенерувати код → завантажити цей код → знову згенерувати».

### 5.3. Model parity validator

Спочатку реалізувати як test helper. Виділяти в окремий runtime/design-time пакет лише після стабілізації.

Порівнювати models після нормалізації через `OriginalType → ReadOnlyType`:

| Область | Що порівнюється |
|---|---|
| Entities | Є потрібний readonly counterpart; немає випадково підмішаних command entities |
| Store objects | Table/view, schema, відповідність колонок конкретному store object |
| Scalars | Model/provider types, nullability, precision/scale, max length |
| Keys | Первинні й alternate keys, склад і порядок properties |
| Relationships | FK/principal keys, cardinality, requiredness, inverse navigation, ownership |
| Поліморфізм | Hierarchy mapping, discriminator property і values |
| Колекції | Skip navigations, join entity/table, доступність backing collection для матеріалізації |
| Filters | Наявність очікуваного filter; фактичний ефект перевіряється запитами |
| Conversion | Сумісність converter/comparer types і читання контрольних значень |

Не вимагати буквальної рівності `IModel`: CLR-типи та деякі accessors навмисно відрізняються. Окремо описати допустимі відмінності.

Не доводити еквівалентність query filters або converters порівнянням `Expression.ToString()`. Для них потрібні поведінкові fixtures: два tenants, soft-delete, null, enum/value-object conversions. Query filters можуть залежати від конкретного екземпляра контексту та його стану. [Global query filters](https://learn.microsoft.com/en-us/ef/core/querying/filters)

## 6. P0: навігації, колекції та value objects

### 6.1. Класифікувати member за його роллю

Поточне правило `IsEntityType` «є source declaration — генеруємо entity twin» занадто широке.

Запропоновані категорії:

```text
Scalar
ConvertedScalar
PrimitiveCollection
ReferenceNavigation
CollectionNavigation
SkipNavigation
Owned
Complex
Ignored
Unknown
```

Джерела для discovery:

- `DbSet<T>`, включно з підтримуваними inherited members;
- `Entity<T>` та явні model registrations;
- конфігурації, які реально застосовуються до вибраного контексту;
- attributes і розпізнані Fluent API calls;
- рекурсивний обхід navigation candidates;
- `Ignore`, `NotMapped`, explicit conversion та інші винятки, які підтримує analyzer.

Не обмежувати discovery тільки `DbSet` або configuration classes: це зламає звичайні entities, знайдені лише через навігації.

Водночас custom reference value object із `HasConversion` не стає entity лише тому, що написаний у цьому solution. Primitive/converted collections теж не можна автоматично трактувати як relationship. [Value conversions](https://learn.microsoft.com/en-us/ef/core/modeling/value-conversions)

`Unknown` має бути явним станом analysis model. Для розпізнаного mapping, який неможливо перенести, потрібна діагностика, а не мовчазна втрата property або залишення command entity всередині readonly-навігації.

### 6.2. Readonly API колекції та матеріалізація EF

Рекомендована форма для звичайної collection navigation:

```csharp
private readonly List<ReadOnlyOrderLine> _lines = new();

public IReadOnlyCollection<ReadOnlyOrderLine> Lines => _lines;
```

Публічна форма декларативно призначена для читання; внутрішня колекція дозволяє EF заповнити зв'язок.

Для наведеної форми в generated model явно узгодити navigation access:

```csharp
modelBuilder.Entity<ReadOnlyOrder>()
    .Navigation(order => order.Lines)
    .HasField("_lines")
    .UsePropertyAccessMode(PropertyAccessMode.Field);
```

Цей фрагмент доповнює вже налаштований relationship. Для вихідного custom backing field потрібно зберегти або свідомо перенести його mapping.

EF потребує придатної до поповнення underlying collection. Масив не є придатним backing store для звичайної collection navigation; `HashSet<T>` має використовувати reference equality. Не робити defensive copy при кожному getter лише заради декларативного readonly. [Collection navigations](https://learn.microsoft.com/en-us/ef/core/modeling/relationships/navigations), [backing fields](https://learn.microsoft.com/en-us/ef/core/modeling/backing-field)

У поточному коді:

- `GetNavigationTargetType` розглядає generic `INamedTypeSymbol` і перший generic argument.
- Це не універсальний спосіб знайти element type для array або custom collection.
- `TypeReferenceRewriter.VisitGenericName` має спеціальне переписування `ValueComparer<List<T>>` у comparer readonly-колекції.

Зміни:

1. Визначати collection element через фактичний `IEnumerable<T>` interface та окремо обробляти `IArrayTypeSymbol`.
2. Перевіряти роль member перед зміною його CLR-типу.
3. Для primitive/converted collection зберігати сумісність property, converter і comparer; не застосовувати relationship rewrite.
4. Для unsupported custom collection видавати diagnostic.
5. Зміну публічного collection accessor оформити як окрему API-зміну, а не масовий прихований patch.

### 6.3. Include залишається нативним

Обов'язкові перевірки:

- reference `Include`;
- collection `Include` з кількома елементами;
- `ThenInclude` через collection і reference;
- filtered include;
- optional reference = null;
- self-reference;
- many-to-many, якщо підтримується;
- кілька колекцій із перевіркою single/split query behavior на підтримуваному provider.

Усі navigation CLR targets у readonly-моделі мають відповідати readonly-графу. Owned/complex values перевіряються за своєю окремою класифікацією.

Не вводити DTO expansion profiles або власний `WithCustomer()` API як обов'язкову заміну `Include`.

## 7. P0: конфігурації мають належати своєму контексту

### 7.1. Не губити другу конфігурацію тієї самої entity

Замінити deduplication за `EntityType` на identity configuration type плюс інформацію про його застосування.

Один `Order` може мати кілька configuration classes або різний mapping у двох контекстах. Потрібно зберегти:

- які конфігурації застосовано;
- до якого контексту;
- фактичний порядок явних викликів;
- аргументи constructors та залежності конфігурацій;
- усі підтримувані `IEntityTypeConfiguration<T>` contracts, якщо клас має більше одного.

Не застосовувати всі знайдені configurations до всіх контекстів. Fluent API виклики можуть перевизначати попередні налаштування, тому довільне сортування змінює поведінку. [Model configuration](https://learn.microsoft.com/en-us/ef/core/modeling/)

### 7.2. Не забруднювати оригінальну модель generated configurations

Особливо важливий сценарій:

```csharp
modelBuilder.ApplyConfigurationsFromAssembly(typeof(SalesDbContext).Assembly);
```

Якщо генератор додає до тієї самої assembly `IEntityTypeConfiguration<ReadOnlyOrder>`, цей виклик у **оригінальному** контексті також може її знайти. Переписати виклик лише у readonly-контексті недостатньо.

Рекомендований напрям:

- Generated mapping helpers за замовчуванням не реалізують `IEntityTypeConfiguration<T>`.
- Для stateless configuration генерується plain/static helper із `Configure(EntityTypeBuilder<ReadOnlyOrder>)`.
- Для stateful configuration — helper із потрібними constructor arguments, якщо цей shape підтримано.
- Generated readonly-контекст викликає helpers явно.
- Розпізнаний `ApplyConfiguration(...)` переписується у відповідний явний helper call зі збереженням аргументів.
- Для assembly scanning формується перелік підтримуваних конфігурацій цього call site з урахуванням його predicate.

Схема stateless helper:

```csharp
internal static class ReadOnlyOrderMapping
{
    internal static void Configure(
        EntityTypeBuilder<ReadOnlyOrder> builder)
    {
        builder.ToTable("Orders");
        builder.HasKey(order => order.Id);
    }
}

// У generated OnModelCreating:
ReadOnlyOrderMapping.Configure(
    modelBuilder.Entity<ReadOnlyOrder>());
```

Це потребує окремого rewrite для configuration attributes і складних helper calls; не вважати їх автоматично підтриманими. Якщо assembly/predicate недоступні для статичного аналізу, запропонувати explicit registration або повідомити обмеження.

Порядок `ApplyConfigurationsFromAssembly` не визначений EF. Не обіцяти відтворити довільний випадковий порядок; конфліктні конфігурації потрібно перевести на явні впорядковані виклики. [Assembly configuration scanning](https://learn.microsoft.com/en-us/ef/core/modeling/#applying-all-configurations-in-an-assembly)

Regression gate має перевіряти **обидві** моделі після підключення генератора:

1. Command context не почав включати readonly entities.
2. Readonly context не включає command entities через сторонні configurations.
3. Queries обох контекстів використовують очікувані tables/columns.

## 8. P1: генерація за явною моделлю та стабільна ідентичність

### 8.1. Розділити analysis і emission

Запропоновані компоненти:

```text
Discovery/
  ContextDiscovery
  ConfigurationDiscovery
  EntityGraphDiscovery
Analysis/
  MemberClassifier
  MappingAnalysis
  ContextDependencyResolver
Model/
  ContextGenerationModel
  EntityGenerationModel
  PropertyGenerationModel
  ConfigurationApplicationModel
Naming/
  GeneratedNameResolver
Rewriting/
  TypeReferenceRewriter
  ConfigurationCallRewriter
Emit/
  ContextEmitter
  EntityEmitter
  InterfaceEmitter
  MappingEmitter
Diagnostics/
```

Спочатку виділити компоненти без зміни output, зберігши чинні regression-тести. Потім змінювати правила окремими кроками.

Не переписувати весь `CodeGenerator.cs` одним великим PR.

### 8.2. Явна політика для members

| Member | Запропоноване правило |
|---|---|
| Mapped scalar | Зберегти model type, attributes і mapping; `init` лишити поточним default, коли сумісно |
| Navigation | Замінити target на readonly counterpart; узгодити FK, nullability та backing field |
| Converted value | Зберегти сумісність із converter/comparer; не створювати entity автоматично |
| Custom getter/setter | Зберігати лише з відомими залежностями; інакше diagnostic або явне правило адаптації |
| Constructor | Переписувати signature, initializer і body узгоджено; перейменування identifier недостатньо |
| Domain method | Не переносити автоматично; перевірити, чи retained members не викликають видалений method |
| Base type/interface | Зберегти потрібні mapped members і constraints; не видаляти без аналізу |
| Partial declaration | Обробляти всі parts і їхні using scopes однаково для всіх знайдених типів |

Поточний генератор уже переписує багато initializer/accessor type references. Цю роботу потрібно використати й покрити тестами, а не замінювати твердженням «переписування немає».

Водночас автоматичне копіювання domain behavior не є головною метою query-моделі. Якщо materialization залежить від custom behavior, або його слід коректно підтримати, або чесно визначити unsupported subset.

### 8.3. Одна naming policy для entities, contexts, configurations та source hints

Вимоги:

- Identity враховує namespace, containing types, generic arity та constructed arguments там, де вони потрібні.
- Generic type reference не може втрачати arguments через заміну всього символа на короткий identifier.
- Додавання стороннього namespace/контексту не перейменовує вже згенеровані типи.
- `global::` та escaped identifiers застосовуються послідовно.
- Hint names детерміновані та не мають залежати лише від short name.

Для нового режиму рекомендую фіксований output root для кожного контексту з відтворенням вихідних namespace paths. Наприклад:

```text
Output root: App.QueryModels.Sales

Sales.Domain.Order
  -> App.QueryModels.Sales.Sales.Domain.ReadOnlyOrder

Support.Domain.Order
  -> App.QueryModels.Sales.Support.Domain.ReadOnlyOrder
```

Це явна, стабільна схема. Скорочення namespace prefix можна зробити окремою налаштованою опцією, а не обчислювати з усієї compilation. Для двох контекстів використовуються різні output roots; sharing readonly CLR types — подальша оптимізація.

Наявний namespace mode слід зберегти для сумісності до явної міграції.

### 8.4. Opt-in та origin metadata

Додати явне включення генерації для контексту. Наведений API — пропозиція, його зараз немає:

```csharp
[GenerateReadOnly(OutputNamespace = "App.QueryModels.Sales")]
public partial class SalesDbContext : DbContext
{
    // ...
}
```

Новий режим може використовувати `ForAttributeWithMetadataName`. Поточне автоматичне виявлення зберігати в compatibility mode.

У generated types додати:

- XML comment із посиланням на original type;
- marker/origin metadata з original type і source context;
- `partial` там, де підтримано контрольоване розширення;
- можливість перейти до origin через generated mapping table.

Точні назви marker attributes та interfaces визначити при реалізації. Analyzer має спиратися на marker metadata, а не тільки на `Name.StartsWith("ReadOnly")`.

## 9. CQRS-контракт без зайвого ускладнення

### 9.1. Що зберегти

- Префікс `ReadOnly` на entities.
- Окремий readonly context та query-інтерфейс.
- Наявну заборону `SaveChanges`.
- Нативний `IQueryable<ReadOnlyEntity>`.
- Оригінальну модель як власника schema migrations.

Readonly-контекст не повинен самостійно створювати чи мігрувати продуктову схему. Це також правило для differential integration tests: schema створюється writer-моделлю.

### 9.2. Tracking — настройка query-сценарію

Запропонувати `NoTracking` як задокументований default для нової DI-реєстрації readonly-контексту. Не додавати приховане переналаштування в кожен getter.

Приклад користувацької конфігурації:

```csharp
services.AddDbContext<ReadOnlySalesDbContext>(options =>
    options
        .UseSqlServer(connectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
```

Зміна default для існуючих користувачів є behavior change: вона може вплинути на identity resolution і fixup. Для сценаріїв, де потрібна identity resolution, перевірити й задокументувати `AsNoTrackingWithIdentityResolution`. [Tracking behavior](https://learn.microsoft.com/en-us/ef/core/querying/tracking)

### 9.3. Що не робити першочергово

Не ставити в центр цього roadmap:

- блокування всіх overloads `Add/Attach/Update/Remove`;
- побудову власного query provider заради перехоплення записів;
- deep immutable collections і заборону будь-якої мутації в пам'яті;
- заміну `Include` спеціальним API;
- обов'язкову перебудову моделі в DTO.

`DatabaseFacade` у поточному query-інтерфейсі — окреме API-рішення. Якщо його пізніше звузити, це source-breaking зміна. Для нинішньої декларативної вимоги його видалення не є P0.

Необов'язковий analyzer можна додати після mapping correctness: попереджати про очевидні write calls через readonly context/query та використання command context у явно позначеному query handler. Це допомога з архітектурною дисципліною, без обіцянки повного аналізу всіх шляхів програми.

## 10. P2: справжня інкрементальність

Поточний тест `ReusesSyntaxCandidatesAfterAnUnrelatedSyntaxEdit` перевіряє кешування `ClassCandidates`. Він не доводить, що не запускається повторний emission усієї моделі.

План:

1. Semantic analysis використовує symbols і compilation локально.
2. На виході analysis створюється immutable generation model із value equality.
3. Для кожного контексту обираються тільки його entity/configuration dependencies.
4. Порівнюється саме ця контекстна модель.
5. Emission підписується на неї, а не на compilation-wide aggregate.

Просто розбити output на контексти та зробити `contexts.Combine(allEntities)` недостатньо: зміна `allEntities` усе ще зачепить кожен output.

У generation model не зберігати `Compilation`, `SemanticModel`, Roslyn symbols або syntax nodes як довгоживучий стан. Колекції повинні мати структурну equality; одного `ImmutableArray<T>` недостатньо. Rewritten fragments можна зберігати як детермінований текст після завершення semantic analysis. [Roslyn incremental generator guidance](https://github.com/dotnet/roslyn/blob/main/docs/features/incremental-generators.cookbook.md)

Тести кешування:

- unrelated edit не змінює emission жодного контексту;
- зміна entity контексту A не регенерує незалежний контекст B;
- зміна shared dependency регенерує обидва залежні контексти;
- зміна конфігурації інвалідовує потрібний mapping output.

Cancellation не перетворювати на `RDCTX002`. Перевіряти token у довгих обходах; відокремити очікувану cancellation від помилки генератора.

## 11. Тестування, яке перевіряє основну обіцянку

### 11.1. Новий головний integration fixture

Послідовність:

1. Відкрити окрему тимчасову SQLite database/connection.
2. Створити `SalesDbContext` із writable моделлю.
3. Створити schema через цей контекст.
4. Додати entities і зв'язки через writer та виконати `SaveChangesAsync`.
5. Створити generated readonly-контекст на тій самій БД.
6. Через нього не викликати `EnsureCreated`, `Migrate` або seed SQL.
7. Виконати однакові за змістом queries на обох contexts.
8. Порівняти нормалізовані results та mapping metadata.
9. Перевірити CLR types завантажених readonly-навігацій.

При порівнянні використати скалярні ключі/значення та впорядкувати collections за ключем. Не порівнювати графи через reference equality або рекурсивний JSON із циклами.

Цей fixture має доповнити чинний smoke-тест, а не просто збільшити кількість source snapshots.

### 11.2. Матриця приймання

| ID | Сценарій | Що доводить |
|---|---|---|
| Q01 | Writer створює schema, readonly читає root entity | Відповідність основної таблиці |
| Q02 | Entity знайдена лише через navigation | Discovery і збереження original table/key |
| Q03 | `CategoryId` замість `Id` | CLR rename не руйнує key convention |
| Q04 | `Include(Customer)` | Правильний readonly reference та FK |
| Q05 | `Include(Lines).ThenInclude(Product)` | Колекція матеріалізується й містить readonly targets |
| Q06 | Optional reference, self-reference | Nullability і циклічний граф |
| Q07 | Filtered include, empty collection | Коректні елементи без неочікуваного fixup |
| Q08 | Дві configurations однієї entity | Жодна не втрачена; порядок явних calls збережено |
| Q09 | Assembly scanning в original context | Generated configuration не забруднює writer-модель |
| Q10 | Два contexts з різним mapping одного CLR type | Context-specific configuration ізольована |
| Q11 | Owned values і collection | Ownership та column/FK mapping |
| Q12 | Converted reference value і primitive collection | Не помилково класифіковані як navigations |
| Q13 | TPH discriminator | Читаються вже записані writer-моделлю derived rows |
| Q14 | Many-to-many | Збігаються join table та FK columns |
| Q15 | Soft delete і два tenants | Збережена query-filter поведінка |
| Q16 | Composite/alternate keys, shadow FK | Збережена identity і relationship semantics |
| Q17 | Inherited sets і mapped base members | Виявлення base context не маскує втрату members |
| Q18 | Partial navigation-only entity, aliases у кожному part | Усі declarations обробляються правильно |
| Q19 | Конструктор/property викликає helper method | Коректний output або точний unsupported diagnostic |
| Q20 | Collision context/config/entity names, generics | Немає duplicate hints, ambiguity і втрати type arguments |
| Q21 | Відома непідтримувана конфігурація | Відмова з diagnostic, без мовчазно неповної моделі |
| Q22 | Unrelated / dependent edit | Перевірено output caching, а не тільки syntax candidates |

SQLite підходить для швидкого основного набору. SQL Server-specific schema, store types та provider annotations перевіряти окремим provider suite, якщо заявлена їх підтримка. SQLite не є доказом сумісності всіх provider features.

Залишити всі чинні compilation regressions. Snapshot tests корисні для форми output, але не заміняють database queries.

## 12. Порядок реалізації

Кожний етап — окремий невеликий набір змін із перевірками. Не потрібно спочатку переписувати всю архітектуру.

| Етап | Робота | Умова завершення |
|---|---|---|
| 1. Зафіксувати контракт | Оновити README під декларативний CQRS; додати writer-created database fixture та Q01–Q05; виправити виявлені цими вузькими сценаріями розбіжності | Наявні 31 тести збережені; основний readonly graph читається зі schema writer |
| 2. Виправити model correctness | Original store identities, configuration identity/order, scanning isolation, value/navigation classification | Q02–Q16 проходять для оголошеного subset; непідтримуване має diagnostic |
| 3. Узгодити emission | Analysis model, members/constructors/partials/base handling, collection backing | Q17–Q21; generated output компілюється без помилок |
| 4. Стабілізувати public API | Opt-in, stable naming, origin metadata, контрольовані hooks і tracking configuration | Migration guide та compatibility tests |
| 5. Оптимізувати pipeline | Context dependency filtering, equatable models, cancellation | Q22 і вимірювання emission до/після |
| 6. Підготувати release | Consumer smoke із реального NuGet, задокументована EF/provider matrix, analyzer як optional extension | Відтворюваний consumer build і runtime query |

Не оголошувати entire EF Core supported, якщо перевірений лише subset. Для кожної складної можливості — підтримка з runtime fixture або явне обмеження.

### Перший практичний PR

Рекомендований вузький початок:

1. Додати integration fixture з writer-created schema.
2. Додати `Category.CategoryId`, знайдену тільки через navigation.
3. Додати `Order → Lines → Product` з `Include/ThenInclude`.
4. Відтворити й виправити конкретні mapping/materialization розбіжності, знайдені цими тестами.
5. Уточнити README: `ReadOnly*` — query-model entities для декларативного CQRS.

Цей PR дає перевірювану користь без одночасної зміни namespace policy, generator pipeline та всіх публічних accessor shapes.

### Сумісність

Окремо позначати як breaking:

- зміни generated namespaces або type names;
- зміни accessor/collection types;
- видалення `DatabaseFacade` чи зміна `Set<TEntity>` constraints;
- зміни generated configuration classes, на які користувач уже посилається;
- зміна automatic discovery на opt-in без compatibility mode.

Зміна tracking default є behavior change. Нові diagnostics можуть зупинити build у коді, який раніше генерував неповну модель; їхній rollout потрібно описати в release notes.

## 13. Критерій успіху

Покращений генератор має забезпечувати таку практичну властивість:

> Для оголошеного підтримуваного mapping subset запит через readonly-контекст читає ті самі дані та зв'язки, що й відповідний запит через оригінальний контекст, але весь публічний entity-граф явно позначений типами `ReadOnly*`.

Обов'язкові докази:

- original і readonly models пройшли нормалізовану перевірку;
- readonly queries пройшли на БД, створеній writer-моделлю;
- навігації мають правильні readonly CLR types;
- `Include/ThenInclude` працюють без спеціального DSL;
- відомі межі підтримки описані й діагностуються;
- непов'язані зміни не запускають зайвий emission.

Саме на цю обіцянку варто витрачати основну складність генератора. Префікс `ReadOnly` і окрема query-модель залишаються частиною продуктового задуму.
