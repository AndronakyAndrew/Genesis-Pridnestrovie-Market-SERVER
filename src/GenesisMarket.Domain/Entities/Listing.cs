using GenesisMarket.Domain.Common;
using GenesisMarket.Domain.Enums;

namespace GenesisMarket.Domain.Entities;

/// <summary>
/// Объявление каталога. Цена — в рублях ПМР, целое число (numeric(12,0)).
/// Удаление — мягкое (<see cref="DeletedAt"/> + глобальный query filter).
/// </summary>
public class Listing : BaseEntity, IOwnedResource
{
    /// <summary>Заголовок. Длина 5..120 гарантируется CHECK-констрейнтом БД.</summary>
    public required string Title { get; set; }

    /// <summary>
    /// ЧПУ-адрес: транслитерация Title + короткий хеш Id. Уникален на уровне БД,
    /// генерируется сервером и не меняется при редактировании Title.
    /// </summary>
    public required string Slug { get; set; }

    /// <summary>Описание, до 5000 символов (CHECK на уровне БД).</summary>
    public required string Description { get; set; }

    /// <summary>
    /// Цена в рублях ПМР. null допустим только при <see cref="PriceType.Negotiable"/>.
    /// Согласованность с <see cref="PriceType"/> проверяется CHECK-констрейнтом.
    /// </summary>
    public decimal? Price { get; set; }

    public PriceType PriceType { get; set; } = PriceType.Fixed;

    /// <summary>Код категории (FK на <c>categories.Code</c>).</summary>
    public required string Category { get; set; }

    /// <summary>FK на справочник подкатегорий. Пара (Category, Subcategory) валидируется на сервере.</summary>
    public int SubcategoryId { get; set; }
    public Subcategory? Subcategory { get; set; }

    /// <summary>Код города (FK на <c>cities.Code</c>).</summary>
    public required string City { get; set; }

    /// <summary>Район/микрорайон. До 100 символов (CHECK на уровне БД).</summary>
    public string? District { get; set; }

    public Condition Condition { get; set; } = Condition.NotApplicable;

    /// <summary>
    /// Статус объявления. Для жизненного цикла каталога (публикация, поднятие,
    /// продажа, архивация, восстановление) меняется ТОЛЬКО через доменные методы
    /// этого класса (см. <see cref="Publish"/>, <see cref="Bump"/>, <see cref="Archive"/>,
    /// <see cref="MarkSold"/>, <see cref="ReactivateFromSold"/>, <see cref="RestoreFromArchive"/>),
    /// а не присваиванием в контроллере.
    /// </summary>
    public ListingStatus Status { get; set; } = ListingStatus.Draft;

    /// <summary>
    /// Счётчик просмотров. Извне не редактируется: приватный сеттер,
    /// увеличивается только через <see cref="RegisterView"/> отдельной операцией
    /// (атомарный UPDATE ... SET "ViewsCount" = "ViewsCount" + 1 на уровне запроса).
    /// </summary>
    public int ViewsCount { get; private set; }

    /// <summary>
    /// Денормализованный счётчик добавлений в избранное. Извне не редактируется:
    /// поддерживается триггером БД (<c>favorites_count</c>) при вставке/удалении
    /// строк в <see cref="Favorite"/> — не COUNT на каждый запрос каталога.
    /// </summary>
    public int FavoritesCount { get; private set; }

    /// <summary>
    /// Приоритет в очереди модерации. Обычно 0; поднимается автоматикой жалоб
    /// (N независимых Fraud/Prohibited на объявление) и риск-оценкой при публикации —
    /// тогда объявление встаёт ближе к началу очереди. Извне не редактируется.
    /// </summary>
    public int ModerationPriority { get; private set; }

    /// <summary>
    /// Объявление стоит в очереди модерации (заполнено ⇒ ждёт решения человека).
    /// Не путать со <see cref="Status"/>: очередь ортогональна видимости в каталоге.
    /// <list type="bullet">
    /// <item>PendingReview + заполнено — премодерация, в каталоге НЕТ;</item>
    /// <item>Active + заполнено — постмодерация, в каталоге УЖЕ ЕСТЬ;</item>
    /// <item>Active + null — проверено либо автор доверен, очередь не нужна.</item>
    /// </list>
    /// Единственный признак «показать модератору» — этот, а не Status.
    /// </summary>
    public DateTimeOffset? ReviewQueuedAt { get; private set; }

    /// <summary>
    /// Момент, когда объявление ПЕРВЫЙ раз стало проверенно-активным: одобрено
    /// модератором либо опубликовано автоматически доверенным автором. Проставляется
    /// один раз и не сбрасывается. Служит единицей доверия: счётчик
    /// <c>users.ApprovedListingsCount</c> поддерживается по этому полю триггером БД.
    /// У объявления на постмодерации остаётся null до решения модератора — иначе
    /// автопубликация сама себе накручивала бы доверие.
    /// </summary>
    public DateTimeOffset? ApprovedAt { get; private set; }

    public DateTimeOffset? PublishedAt { get; set; }

    /// <summary>
    /// Момент последнего поднятия («bump»). По нему (с откатом на <see cref="PublishedAt"/>)
    /// строится сортировка каталога по умолчанию и отсчёт срока автоархивации.
    /// Меняется только доменными методами (<see cref="Bump"/>, <see cref="Publish"/>).
    /// </summary>
    public DateTimeOffset? BumpedAt { get; private set; }

    /// <summary>Явный срок архивации после отдельного продления; не влияет на позицию в каталоге.</summary>
    public DateTimeOffset? ArchiveAt { get; private set; }

    /// <summary>Момент ухода в архив. Нужен для окна восстановления (90 дней).</summary>
    public DateTimeOffset? ArchivedAt { get; private set; }

    /// <summary>Момент отметки «продано». Нужен для окна обратного перехода Sold → Active (7 дней).</summary>
    public DateTimeOffset? SoldAt { get; private set; }

    /// <summary>
    /// Момент, когда автору отправлено предупреждение о скорой архивации. Заполнено ⇒
    /// повторно не уведомляем; сбрасывается при поднятии/восстановлении. Обеспечивает
    /// идемпотентность джоба автоархивации.
    /// </summary>
    public DateTimeOffset? ArchiveWarningAt { get; private set; }

    /// <summary>
    /// Демонстрационное объявление: пример, выложенный с аккаунта модератора, чтобы
    /// каталог не был пустым. Настоящей сделки за ним нет, поэтому контакты по нему
    /// не раскрываются (404), а на витрине оно не показывается «продвинутым».
    /// Через API не редактируется — ни в Create, ни в Update его нет.
    /// </summary>
    public bool IsExample { get; set; }

    /// <summary>Метка мягкого удаления. Заполнена ⇒ объявление скрыто query-фильтром.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>Скрыть объявление без физического удаления истории и связанной репутации.</summary>
    public void SoftDelete(DateTimeOffset now)
    {
        if (DeletedAt is not null)
            return;

        if (Status != ListingStatus.Archived)
            Archive(now);
        DeletedAt = now;
        UpdatedAt = now;
    }

    // ---- Отклонение модератором ----
    // Втроём описывают последний отказ. Отдаются ТОЛЬКО владельцу: посторонним
    // знать, за что объявление сняли, незачем. Меняются только через Reject/
    // ClearRejection — присваивание снаружи, как и со статусом, не предусмотрено.

    /// <summary>Код причины последнего отклонения. null ⇒ объявление не отклоняли.</summary>
    public RejectionReasonCode? RejectionReasonCode { get; private set; }

    /// <summary>
    /// Комментарий модератора к отказу, до 500 символов. Обязателен при коде
    /// <see cref="Enums.RejectionReasonCode.Other"/> — иначе автор не поймёт, что чинить.
    /// </summary>
    public string? RejectionComment { get; private set; }

    /// <summary>Когда отклонили. null ⇒ объявление не отклоняли (либо отказ снят).</summary>
    public DateTimeOffset? RejectedAt { get; private set; }

    /// <summary>
    /// Когда модератор вернул объявление автору на доработку (<see cref="RequestRevision"/>).
    /// Заполнено вместе с <see cref="RejectionReasonCode"/> у черновика: причина та же,
    /// но это не отказ — <see cref="RejectedAt"/> пуст, и триггер доверия автора
    /// (<c>listings_trust_sync</c>, реагирует на переход в rejected) не срабатывает.
    /// Снимается вместе с причиной при повторной публикации.
    /// </summary>
    public DateTimeOffset? RevisionRequestedAt { get; private set; }

    // ---- Назначение модератору ----

    /// <summary>
    /// Модератор, взявший объявление из очереди на себя («Назначить на меня»).
    /// Только организационная метка: решать может любой модератор. Снимается любым
    /// решением — объявление уходит из очереди.
    /// </summary>
    public Guid? ReviewAssigneeId { get; private set; }

    /// <summary>Когда объявление назначено модератору.</summary>
    public DateTimeOffset? ReviewAssignedAt { get; private set; }

    // Владелец. Проверяется на сервере в каждом мутирующем эндпоинте.
    public Guid OwnerId { get; set; }
    public User? Owner { get; set; }

    /// <summary>
    /// Приглашение продавца, из черновика которого создано объявление (null — обычное).
    /// Такое объявление публикуется только с согласием владельца (<see cref="PublicationConsent"/>).
    /// </summary>
    public Guid? SourceInvitationId { get; set; }

    /// <summary>Сотрудник, подготовивший черновик (журнал: кто подготовил, кто опубликовал).</summary>
    public Guid? PreparedByUserId { get; set; }

    /// <summary>
    /// Идентификатор канала/чата, куда объявление было опубликовано в Telegram
    /// (маршрутизация категория → канал; может отличаться от общего канала). Заполнен
    /// вместе с <see cref="TelegramMessageId"/> — нужен, чтобы позже отредактировать
    /// именно тот пост (пометки «Продано»/«Снято»). null ⇒ в канал ещё не постили.
    /// </summary>
    public string? TelegramChatId { get; set; }

    /// <summary>
    /// message_id опубликованного поста в Telegram (см. <see cref="TelegramChatId"/>).
    /// Заполняется обработчиком outbox после успешной отправки. null ⇒ поста нет
    /// (не публиковали, отправка не удалась или пост был удалён вручную).
    /// </summary>
    public long? TelegramMessageId { get; set; }

    /// <summary>
    /// Когда объявление было опубликовано в Telegram-канале (UTC). Заполняется вместе
    /// с <see cref="TelegramMessageId"/>. null ⇒ в канал ещё не постили.
    /// </summary>
    public DateTimeOffset? TelegramPublishedAt { get; set; }

    public ICollection<ListingImage> Images { get; set; } = new List<ListingImage>();

    /// <summary>
    /// Привязать объявление к опубликованному посту канала. Единственная точка записи
    /// координат поста (chatId + messageId + момент публикации) — вызывается публикатором
    /// канала после успешного sendPhoto.
    /// </summary>
    public void AttachChannelPost(string chatId, long messageId, DateTimeOffset publishedAt)
    {
        TelegramChatId = chatId;
        TelegramMessageId = messageId;
        TelegramPublishedAt = publishedAt;
    }

    /// <summary>Единственная точка изменения счётчика просмотров в доменной модели.</summary>
    public void RegisterView() => ViewsCount++;

    // ---- Переходы жизненного цикла (единственный способ менять статус/метки каталога) ----

    /// <summary>
    /// Публикация черновика: Draft → Active | PendingReview. Фиксирует <see cref="PublishedAt"/>;
    /// для попавшего в каталог объявления задаёт и <see cref="BumpedAt"/> (позиция в каталоге).
    /// Режим (без проверки / постмодерация / премодерация) решает политика модерации
    /// и передаёт в <paramref name="mode"/>; <paramref name="priority"/> — риск-приоритет
    /// в очереди (учитывается только для режимов с проверкой).
    /// </summary>
    public void Publish(PublishMode mode, DateTimeOffset now, int priority = 0)
    {
        if (Status != ListingStatus.Draft)
            throw new InvalidOperationException($"Опубликовать можно только черновик (текущий статус: {Status}).");

        Status = mode == PublishMode.PreReview ? ListingStatus.PendingReview : ListingStatus.Active;
        PublishedAt = now;
        ArchiveAt = null;
        if (Status == ListingStatus.Active)
            BumpedAt = now;

        if (mode == PublishMode.Auto)
        {
            // Автор доверен — проверка не нужна, объявление сразу идёт в зачёт доверия.
            ApprovedAt ??= now;
        }
        else
        {
            ReviewQueuedAt = now;
            ModerationPriority = priority;
        }

        ArchiveWarningAt = null;
        ClearRejection();
        UpdatedAt = now;
    }

    /// <summary>
    /// Вернуть уже опубликованное объявление на проверку — после существенной правки
    /// или автофлага жалоб. <see cref="PublishMode.PreReview"/> дополнительно убирает
    /// объявление из каталога (Active → PendingReview), <see cref="PublishMode.PostReview"/>
    /// оставляет его на витрине. <see cref="PublishMode.Auto"/> — no-op (проверка не нужна).
    /// Приоритет только повышается: автофлаг жалоб не должен опускаться до риск-оценки.
    /// Место в очереди при повторном вызове сохраняется (FIFO не сбрасывается).
    /// </summary>
    public void SendToReview(PublishMode mode, DateTimeOffset now, int priority = 0)
    {
        if (mode == PublishMode.Auto)
            return;
        if (Status is not (ListingStatus.Active or ListingStatus.PendingReview))
            throw new InvalidOperationException(
                $"На проверку можно вернуть только опубликованное объявление (текущий статус: {Status}).");

        if (mode == PublishMode.PreReview)
            Status = ListingStatus.PendingReview;

        ReviewQueuedAt ??= now;
        ModerationPriority = Math.Max(ModerationPriority, priority);
        UpdatedAt = now;
    }

    /// <summary>
    /// Одобрение модератором: снимает объявление с очереди и делает его активным.
    /// Работает и для премодерации (PendingReview → Active), и для постмодерации
    /// (Active остаётся Active). Фиксирует <see cref="ApprovedAt"/> — с этого момента
    /// объявление идёт в зачёт доверия автора.
    /// </summary>
    public void Approve(DateTimeOffset now)
    {
        if (ReviewQueuedAt is null)
            throw new InvalidOperationException("Объявление не находится в очереди модерации.");

        Status = ListingStatus.Active;
        PublishedAt ??= now;
        BumpedAt ??= now;
        ApprovedAt ??= now;
        ReviewQueuedAt = null;
        ModerationPriority = 0;
        ArchiveWarningAt = null;
        ClearAssignment();
        // Одобрение снимает прошлый отказ: иначе у активного объявления
        // осталась бы висеть причина, по которой его когда-то отклонили.
        ClearRejection();
        UpdatedAt = now;
    }

    /// <summary>
    /// Отклонение модератором: снимает с очереди и убирает из каталога. Допустимо
    /// и для премодерации, и для постмодерации (объявление уже было на витрине —
    /// пост в канале снимает вызывающий).
    ///
    /// Причина сохраняется на объявлении, а не только уходит письмом: автор должен
    /// видеть в своей выдаче, что именно исправить, иначе он публикует то же самое
    /// заново. Комментарий обязателен при <see cref="Enums.RejectionReasonCode.Other"/> —
    /// проверку делает вызывающий, домену незачем знать про коды ответов.
    /// </summary>
    public void Reject(RejectionReasonCode reason, string? comment, DateTimeOffset now)
    {
        if (ReviewQueuedAt is null)
            throw new InvalidOperationException("Объявление не находится в очереди модерации.");

        Status = ListingStatus.Rejected;
        RejectionReasonCode = reason;
        RejectionComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        RejectedAt = now;
        RevisionRequestedAt = null;
        ReviewQueuedAt = null;
        ModerationPriority = 0;
        ClearAssignment();
        UpdatedAt = now;
    }

    /// <summary>
    /// Вернуть автору на доработку: снимает с очереди и переводит в черновик с причиной.
    /// Отличие от <see cref="Reject"/> — это не отказ: статус Draft, а не Rejected, поэтому
    /// триггер доверия не фиксирует автору <c>LastRejectedAt</c> и автопубликация ему не
    /// закрывается. Автор правит черновик и публикует заново; <see cref="Publish"/> снимет
    /// причину. Пост в канале (если объявление было в каталоге) снимает вызывающий.
    /// </summary>
    public void RequestRevision(RejectionReasonCode reason, string? comment, DateTimeOffset now)
    {
        if (ReviewQueuedAt is null)
            throw new InvalidOperationException("Объявление не находится в очереди модерации.");

        Status = ListingStatus.Draft;
        RejectionReasonCode = reason;
        RejectionComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        RejectedAt = null;
        RevisionRequestedAt = now;
        ReviewQueuedAt = null;
        ModerationPriority = 0;
        ClearAssignment();
        UpdatedAt = now;
    }

    /// <summary>
    /// Назначить объявление в очереди модератору. Повторное назначение перезаписывает —
    /// проверку «не перехватывать чужое» делает вызывающий (он же знает про force).
    /// </summary>
    public void AssignReview(Guid moderatorId, DateTimeOffset now)
    {
        if (ReviewQueuedAt is null)
            throw new InvalidOperationException("Объявление не находится в очереди модерации.");

        ReviewAssigneeId = moderatorId;
        ReviewAssignedAt = now;
    }

    /// <summary>Снять назначение (вернуть объявление в общую очередь).</summary>
    public void UnassignReview() => ClearAssignment();

    private void ClearAssignment()
    {
        ReviewAssigneeId = null;
        ReviewAssignedAt = null;
    }

    /// <summary>
    /// Поднятие: обновляет <see cref="BumpedAt"/> у активного объявления и сбрасывает
    /// отметку предупреждения об архивации. Соблюдение лимита частоты — забота вызывающего.
    /// </summary>
    public void Bump(DateTimeOffset now)
    {
        if (Status != ListingStatus.Active)
            throw new InvalidOperationException($"Поднять можно только активное объявление (текущий статус: {Status}).");

        BumpedAt = now;
        ArchiveAt = null;
        ArchiveWarningAt = null;
        UpdatedAt = now;
    }

    /// <summary>Продлить срок активного объявления без изменения позиции в каталоге.</summary>
    public void ExtendArchive(DateTimeOffset archiveAt, DateTimeOffset now)
    {
        if (Status != ListingStatus.Active)
            throw new InvalidOperationException($"Продлить можно только активное объявление (текущий статус: {Status}).");

        ArchiveAt = archiveAt;
        ArchiveWarningAt = null;
        UpdatedAt = now;
    }

    /// <summary>
    /// Уход в архив: любой статус → Archived (кроме уже архивного — идемпотентно).
    /// Фиксирует <see cref="ArchivedAt"/> для окна восстановления.
    /// </summary>
    public void Archive(DateTimeOffset now)
    {
        if (Status == ListingStatus.Archived)
            return; // повторный вызов ничего не меняет

        Status = ListingStatus.Archived;
        ArchivedAt = now;
        UpdatedAt = now;
    }

    /// <summary>
    /// Отметка, что автору отправлено предупреждение о скорой архивации.
    /// Идемпотентность джоба: после вызова объявление в выборку предупреждений не попадает.
    /// </summary>
    public void MarkArchiveWarned(DateTimeOffset now)
    {
        ArchiveWarningAt = now;
        UpdatedAt = now;
    }

    /// <summary>
    /// Отметить проданным: Active → Sold. Объявление остаётся доступным по прямой ссылке,
    /// но уходит из каталога. Фиксирует <see cref="SoldAt"/> для окна обратного перехода.
    /// </summary>
    public void MarkSold(DateTimeOffset now)
    {
        if (Status != ListingStatus.Active)
            throw new InvalidOperationException($"Отметить проданным можно только активное объявление (текущий статус: {Status}).");

        Status = ListingStatus.Sold;
        SoldAt = now;
        UpdatedAt = now;
    }

    /// <summary>
    /// Обратный переход из продажи: Sold → Active. Позицию в каталоге (<see cref="BumpedAt"/>)
    /// намеренно НЕ обновляем, чтобы «продал/вернул» не использовали для поднятия.
    /// Соблюдение окна (7 дней с <see cref="SoldAt"/>) — забота вызывающего.
    /// </summary>
    public void ReactivateFromSold(DateTimeOffset now)
    {
        if (Status != ListingStatus.Sold)
            throw new InvalidOperationException($"Вернуть в продажу можно только проданное объявление (текущий статус: {Status}).");

        Status = ListingStatus.Active;
        SoldAt = null;
        ArchiveAt = null;
        UpdatedAt = now;
    }

    /// <summary>
    /// Восстановление из архива: Archived → Active | PendingReview. Восстановление
    /// не является поднятием: <see cref="BumpedAt"/> очищается, а позиция в каталоге
    /// сохраняется на основе исходной публикации.
    /// Режим проверки (<paramref name="mode"/>) даёт та же политика модерации, что и при
    /// публикации; соблюдение окна (90 дней с <see cref="ArchivedAt"/>) — забота вызывающего.
    /// </summary>
    public void RestoreFromArchive(PublishMode mode, DateTimeOffset now, int priority = 0)
    {
        if (Status != ListingStatus.Archived)
            throw new InvalidOperationException($"Восстановить можно только архивное объявление (текущий статус: {Status}).");

        Status = mode == PublishMode.PreReview ? ListingStatus.PendingReview : ListingStatus.Active;
        ArchivedAt = null;
        ArchiveAt = null;
        if (Status == ListingStatus.Active)
        {
            BumpedAt = null;
            ArchiveWarningAt = null;
        }

        if (mode == PublishMode.Auto)
            ApprovedAt ??= now;
        else
        {
            ReviewQueuedAt ??= now;
            ModerationPriority = Math.Max(ModerationPriority, priority);
        }

        ClearRejection();
        UpdatedAt = now;
    }

    /// <summary>
    /// Снять отметку об отказе. Вызывается всеми переходами, возвращающими
    /// объявление в оборот: иначе причина прошлого отказа висела бы на уже
    /// исправленной версии и путала автора сильнее, чем её отсутствие.
    /// Живёт здесь, а не в контроллерах, чтобы новый переход не забыл про очистку.
    /// </summary>
    private void ClearRejection()
    {
        RejectionReasonCode = null;
        RejectionComment = null;
        RejectedAt = null;
        RevisionRequestedAt = null;
    }
}
