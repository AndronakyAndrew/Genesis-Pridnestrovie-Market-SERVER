using GenesisMarket.Domain.Entities;
using GenesisMarket.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace GenesisMarket.Infrastructure.Persistence;

/// <summary>
/// Единственный DbContext приложения. Изменение схемы — только миграцией EF Core.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Profile> Profiles => Set<Profile>();
    public DbSet<BusinessProfile> BusinessProfiles => Set<BusinessProfile>();
    public DbSet<ShopPickupPoint> ShopPickupPoints => Set<ShopPickupPoint>();
    public DbSet<ShopPinnedListing> ShopPinnedListings => Set<ShopPinnedListing>();
    public DbSet<Listing> Listings => Set<Listing>();
    public DbSet<Subcategory> Subcategories => Set<Subcategory>();
    public DbSet<ListingImage> ListingImages => Set<ListingImage>();
    public DbSet<Favorite> Favorites => Set<Favorite>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<VerificationCode> VerificationCodes => Set<VerificationCode>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<SearchMiss> SearchMisses => Set<SearchMiss>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ContactReveal> ContactReveals => Set<ContactReveal>();
    public DbSet<Review> Reviews => Set<Review>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<ModerationLog> ModerationLogs => Set<ModerationLog>();
    public DbSet<BlockedCard> BlockedCards => Set<BlockedCard>();
    public DbSet<SavedSearch> SavedSearches => Set<SavedSearch>();
    public DbSet<FeedbackMessage> FeedbackMessages => Set<FeedbackMessage>();
    public DbSet<ChannelPostQueue> ChannelPostQueue => Set<ChannelPostQueue>();
    public DbSet<LinkClick> LinkClicks => Set<LinkClick>();
    public DbSet<ProjectRoleAssignment> ProjectRoles => Set<ProjectRoleAssignment>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<RoleChange> RoleChanges => Set<RoleChange>();
    public DbSet<UserTwoFactor> TwoFactors => Set<UserTwoFactor>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<MfaChallenge> MfaChallenges => Set<MfaChallenge>();
    public DbSet<CatalogCity> Cities => Set<CatalogCity>();
    public DbSet<CatalogCategory> Categories => Set<CatalogCategory>();
    public DbSet<SellerInvitation> SellerInvitations => Set<SellerInvitation>();
    public DbSet<InvitationDraft> InvitationDrafts => Set<InvitationDraft>();
    public DbSet<InvitationDraftPhoto> InvitationDraftPhotos => Set<InvitationDraftPhoto>();
    public DbSet<PublicationConsent> PublicationConsents => Set<PublicationConsent>();
    public DbSet<AccountNotificationPreference> NotificationPreferences => Set<AccountNotificationPreference>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // pg_trgm — для fuzzy-fallback поиска по опечаткам (similarity()).
        modelBuilder.HasPostgresExtension("pg_trgm");

        // ---- Native enum-типы PostgreSQL (не строки, не числа) ----
        // Метки формирует LowerCaseNameTranslator. Тот же транслятор Npgsql
        // применяет при runtime-маппинге (auto-map из модели при UseNpgsql(строка)).
        var tr = LowerCaseNameTranslator.Instance;
        modelBuilder.HasPostgresEnum<Condition>(name: "condition", nameTranslator: tr);
        modelBuilder.HasPostgresEnum<ListingStatus>(name: "listing_status", nameTranslator: tr);
        modelBuilder.HasPostgresEnum<PriceType>(name: "price_type", nameTranslator: tr);

        // Конфигурации сущностей — из этой же сборки.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
