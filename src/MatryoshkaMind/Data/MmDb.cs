using Microsoft.EntityFrameworkCore;

namespace MatryoshkaMind.Data;

public sealed class MmDb(DbContextOptions<MmDb> options) : DbContext(options)
{
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Turn> Turns => Set<Turn>();
    public DbSet<Passage> Passages => Set<Passage>();
    public DbSet<Anchor> Anchors => Set<Anchor>();
    public DbSet<GlossaryTerm> Glossary => Set<GlossaryTerm>();
    public DbSet<AgentFile> AgentFiles => Set<AgentFile>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Session>().HasIndex(x => x.UpdatedUtc);
        b.Entity<Turn>().HasIndex(x => x.SessionId);
        b.Entity<Passage>().HasIndex(x => x.TurnId);
        b.Entity<Anchor>().HasIndex(x => x.TurnId);
        b.Entity<GlossaryTerm>().HasIndex(x => x.Key).IsUnique();
        b.Entity<AgentFile>().HasKey(x => x.Path);
        b.Entity<Passage>().Property(x => x.Modes).HasConversion<int>();
    }
}
