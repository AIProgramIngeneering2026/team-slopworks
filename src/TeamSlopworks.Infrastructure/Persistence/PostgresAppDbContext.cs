using Microsoft.EntityFrameworkCore;

namespace TeamSlopworks.Infrastructure.Persistence;

public sealed class PostgresAppDbContext(DbContextOptions<PostgresAppDbContext> options) : AppDbContext(options);
