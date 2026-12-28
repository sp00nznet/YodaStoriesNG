using YodaStoriesNG.Engine.Data;

namespace YodaStoriesNG.Engine.Game;

/// <summary>
/// Tracks ammo and durability for a weapon.
/// </summary>
public class WeaponAmmoState
{
    public int TileId { get; set; }
    public int CurrentAmmo { get; set; }
    public int MaxAmmo { get; set; }
    public int Damage { get; set; }
    public bool IsSingleUse { get; set; }
}

/// <summary>
/// Represents the current state of the game.
/// </summary>
public class GameState
{
    // Player state
    public int PlayerX { get; set; }
    public int PlayerY { get; set; }
    public Direction PlayerDirection { get; set; } = Direction.Down;
    public int Health { get; set; } = 768;
    public int MaxHealth { get; set; } = 768;

    // Current zone
    public int CurrentZoneId { get; set; }
    public Zone? CurrentZone { get; set; }
    public int PreviousZoneId { get; set; } = -1;  // For "return" doors (65535 destination)

    // Inventory
    public List<int> Inventory { get; set; } = new();
    public int? SelectedWeapon { get; set; }
    public int? SelectedItem { get; set; }

    // Game variables (used by scripts)
    public Dictionary<int, int> Variables { get; set; } = new();
    public Dictionary<int, int> Counters { get; set; } = new();

    /// <summary>Each zone's random value, from RollDice/SetRandom (WebFun zone.random).</summary>
    public Dictionary<int, int> ZoneRandom { get; set; } = new();
    public Dictionary<int, int> ZoneRolls { get; set; } = new();

    /// <summary>Actions turned off by DisableAction, as (zone id, action index), for the rest of the game.</summary>
    public HashSet<(int Zone, int Action)> DisabledActions { get; set; } = new();

    // Quest state
    public HashSet<int> SolvedZones { get; set; } = new();
    public int GamesWon { get; set; }

    // Zone tracking
    public HashSet<int> VisitedZones { get; set; } = new();

    // Score tracking
    public DateTime GameStartTime { get; set; } = DateTime.Now;
    public WorldSize WorldSize { get; set; } = WorldSize.Medium;

    /// <summary>A player setting, so Reset leaves it alone and saves do not carry it.</summary>
    public CombatDifficulty Difficulty { get; set; } = CombatDifficulty.Medium;

    /// <summary>
    /// Takes an enemy hit off the hero's health and returns what it cost. The original's
    /// slider divides damage by floor(100 / difficulty) (WebFun hero.ts), so Hard hurts twice
    /// as much as Medium and Easy half as much.
    /// </summary>
    public int HurtHero(int damage)
    {
        damage = Difficulty switch
        {
            CombatDifficulty.Easy => (damage + 1) / 2,
            CombatDifficulty.Hard => damage * 2,
            _ => damage,
        };
        Health -= damage;
        return damage;
    }

    public int TotalSectors { get; set; } = 0;  // Total puzzle sectors in this world

    // Game flags
    public bool IsGameOver { get; set; }
    public bool IsGameWon { get; set; }
    public bool IsPaused { get; set; }
    public bool HasLocator { get; set; }  // Has picked up R2D2/locator droid
    public bool HeroVisible { get; set; } = true;  // For HideHero/ShowHero script instructions

    // Animation state
    public int AnimationFrame { get; set; }
    public double AnimationTimer { get; set; }

    // Visual feedback
    public double DamageFlashTimer { get; set; }
    public double AttackFlashTimer { get; set; }

    // Attack state
    public bool IsAttacking { get; set; }
    public double AttackTimer { get; set; }

    // Weapons (can have multiple, toggle between them)
    public List<int> Weapons { get; set; } = new();
    public int CurrentWeaponIndex { get; set; }

    // Weapon ammo tracking (key = tile ID)
    public Dictionary<int, WeaponAmmoState> WeaponAmmo { get; set; } = new();

    // Camera position (for large zones)
    public int CameraX { get; set; }
    public int CameraY { get; set; }

    // X-Wing position (for rendering in Dagobah zones)
    public (int X, int Y)? XWingPosition { get; set; }

    // NPCs in current zone
    public List<NPC> ZoneNPCs { get; set; } = new();
    public bool SmoothMovementEnabled { get; set; }
    // Native monster indices remain stable, even after their actors are defeated.
    public HashSet<string> DefeatedMonsters { get; set; } = new();
    public HashSet<string> DisabledMonsters { get; set; } = new();

    // Active projectiles
    public List<Projectile> Projectiles { get; set; } = new();

    // Track collected objects by zone (key = "zoneId_x_y")
    public HashSet<string> CollectedObjects { get; set; } = new();

    /// <summary>
    /// Resets the game state for a new game.
    /// </summary>
    public void Reset()
    {
        PlayerX = 4;
        PlayerY = 4;
        PlayerDirection = Direction.Down;
        Health = MaxHealth;
        CurrentZoneId = 0;
        CurrentZone = null;
        Inventory.Clear();
        SelectedWeapon = null;
        SelectedItem = null;
        Variables.Clear();
        Counters.Clear();
        ZoneRandom.Clear();
        ZoneRolls.Clear();
        DisabledActions.Clear();
        SolvedZones.Clear();
        VisitedZones.Clear();
        IsGameOver = false;
        IsGameWon = false;
        IsPaused = false;
        HasLocator = false;
        HeroVisible = true;
        AnimationFrame = 0;
        AnimationTimer = 0;
        CameraX = 0;
        CameraY = 0;
        ZoneNPCs.Clear();
        DefeatedMonsters.Clear();
        DisabledMonsters.Clear();
        CollectedObjects.Clear();
        IsAttacking = false;
        AttackTimer = 0;
        Weapons.Clear();
        CurrentWeaponIndex = 0;
        WeaponAmmo.Clear();
        Projectiles.Clear();
        GameStartTime = DateTime.Now;
        TotalSectors = 0;
    }

    /// <summary>
    /// Calculates the end-game score (Force Factor for Yoda, Indy Quotient for Indy).
    /// Score is based on: Time, Puzzle Completion, Difficulty, and Exploration.
    /// </summary>
    public (int total, int time, int puzzles, int difficulty, int exploration) CalculateScore()
    {
        // World size as number: Small=1, Medium=2, Large=3, XtraLarge=4
        int worldSizeValue = WorldSize switch
        {
            WorldSize.Small => 1,
            WorldSize.Medium => 2,
            WorldSize.Large => 3,
            WorldSize.XtraLarge => 4,
            _ => 2
        };

        // Time component (200 points max)
        double elapsedSeconds = (DateTime.Now - GameStartTime).TotalSeconds;
        double timeValue = (elapsedSeconds / 60.0) - (5 * worldSizeValue);
        int timeScore;
        if (timeValue <= 0)
            timeScore = 200;
        else
            timeScore = Math.Max(0, 200 - (int)(20 * timeValue));

        // Puzzle completion (100 points max - percentage of sectors solved)
        int puzzleScore = TotalSectors > 0
            ? (int)((SolvedZones.Count * 100.0) / TotalSectors)
            : 100;
        puzzleScore = Math.Min(100, puzzleScore);

        // Difficulty (100 points max), the original's ceil(slider / 10) steps at 25, 50 and 100
        int difficultyScore = Difficulty switch
        {
            CombatDifficulty.Easy => 30,
            CombatDifficulty.Hard => 100,
            _ => 50,
        };

        // Exploration (100 points max - percentage of zones visited vs world size)
        int expectedZones = worldSizeValue * 10; // Rough estimate
        int explorationScore = Math.Min(100, (int)((VisitedZones.Count * 100.0) / expectedZones));

        int totalScore = timeScore + puzzleScore + difficultyScore + explorationScore;
        return (totalScore, timeScore, puzzleScore, difficultyScore, explorationScore);
    }

    /// <summary>
    /// Gets a game variable, returning 0 if not set.
    /// </summary>
    public int GetVariable(int id) =>
        Variables.TryGetValue(id, out var value) ? value : 0;

    /// <summary>
    /// Sets a game variable.
    /// </summary>
    public void SetVariable(int id, int value) =>
        Variables[id] = value;

    /// <summary>
    /// Gets a counter, returning 0 if not set.
    /// </summary>
    public int GetCounter(int id) =>
        Counters.TryGetValue(id, out var value) ? value : 0;

    /// <summary>
    /// Sets a counter.
    /// </summary>
    public void SetCounter(int id, int value) =>
        Counters[id] = value;

    /// <summary>
    /// Adds to a counter.
    /// </summary>
    public void AddToCounter(int id, int amount)
    {
        var current = GetCounter(id);
        Counters[id] = current + amount;
    }

    // The reserved script-variable range persists these counters in existing saves.
    public int GetSectorCounter(int zoneId) => GetVariable(zoneId + 3000);
    public void SetSectorCounter(int zoneId, int value) => SetVariable(zoneId + 3000, value);

    /// <summary>
    /// Checks if the player has an item.
    /// </summary>
    public bool HasItem(int itemId) =>
        Inventory.Contains(itemId) || Weapons.Contains(itemId);

    /// <summary>
    /// Adds an item to inventory (allows duplicates for stacking).
    /// </summary>
    public void AddItem(int itemId)
    {
        if (itemId >= 0) Inventory.Add(itemId);
    }

    /// <summary>
    /// Removes an item from inventory.
    /// </summary>
    public void RemoveItem(int itemId)
    {
        // Equipped copies live outside Inventory; script removal still consumes one
        // real copy. Removing a reserve must leave the equipped copy intact.
        bool removed = Inventory.Remove(itemId);
        if (!removed && SelectedWeapon == itemId)
        {
            SelectedWeapon = null;
            removed = true;
        }
        if (!Inventory.Contains(itemId) && SelectedWeapon != itemId && (removed || Weapons.Contains(itemId)))
        {
            Weapons.Remove(itemId);
            WeaponAmmo.Remove(itemId);
            int selectedIndex = SelectedWeapon.HasValue ? Weapons.IndexOf(SelectedWeapon.Value) : -1;
            CurrentWeaponIndex = selectedIndex >= 0 ? selectedIndex : Math.Clamp(CurrentWeaponIndex, 0, Math.Max(0, Weapons.Count - 1));
        }
        if (SelectedItem == itemId && !Inventory.Contains(itemId))
            SelectedItem = null;
    }

    /// <summary>
    /// Marks a zone as solved.
    /// </summary>
    public void MarkZoneSolved(int zoneId) =>
        SolvedZones.Add(zoneId);

    /// <summary>
    /// Checks if a zone is solved.
    /// </summary>
    public bool IsZoneSolved(int zoneId) =>
        SolvedZones.Contains(zoneId);

    /// <summary>
    /// Marks a zone as visited.
    /// </summary>
    public void MarkZoneVisited(int zoneId) =>
        VisitedZones.Add(zoneId);

    /// <summary>
    /// Checks if a zone has been visited.
    /// </summary>
    public bool IsZoneVisited(int zoneId) =>
        VisitedZones.Contains(zoneId);

    /// <summary>
    /// Marks an object at a position as collected.
    /// </summary>
    public void MarkObjectCollected(int zoneId, int x, int y) =>
        CollectedObjects.Add($"{zoneId}_{x}_{y}");

    /// <summary>
    /// Checks if an object at a position has been collected.
    /// </summary>
    public bool IsObjectCollected(int zoneId, int x, int y) =>
        CollectedObjects.Contains($"{zoneId}_{x}_{y}");

    /// <summary>
    /// Gets the ammo state for a weapon, or null if not tracked.
    /// </summary>
    public WeaponAmmoState? GetWeaponAmmo(int tileId) =>
        WeaponAmmo.TryGetValue(tileId, out var state) ? state : null;

    /// <summary>
    /// Initializes ammo tracking for a weapon when picked up.
    /// </summary>
    public void InitializeWeaponAmmo(int tileId, int maxAmmo, int damage, bool isSingleUse = false)
    {
        if (!WeaponAmmo.ContainsKey(tileId))
        {
            WeaponAmmo[tileId] = new WeaponAmmoState
            {
                TileId = tileId,
                CurrentAmmo = maxAmmo,
                MaxAmmo = maxAmmo,
                Damage = damage,
                IsSingleUse = isSingleUse
            };
        }
    }

    /// <summary>
    /// Consumes ammo for a weapon. Returns true if ammo was available.
    /// </summary>
    public bool ConsumeWeaponAmmo(int tileId, int amount = 1)
    {
        if (WeaponAmmo.TryGetValue(tileId, out var state))
        {
            if (state.CurrentAmmo >= amount)
            {
                state.CurrentAmmo -= amount;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Gets the remaining ammo for a weapon.
    /// </summary>
    public int GetRemainingAmmo(int tileId) =>
        WeaponAmmo.TryGetValue(tileId, out var state) ? state.CurrentAmmo : 0;

    /// <summary>
    /// Checks if a weapon is out of ammo.
    /// </summary>
    public bool IsWeaponEmpty(int tileId) =>
        WeaponAmmo.TryGetValue(tileId, out var state) && state.CurrentAmmo <= 0;

    /// <summary>
    /// Removes a depleted weapon from inventory and weapons list.
    /// </summary>
    public void RemoveDepletedWeapon(int tileId)
    {
        // The spent equipped copy is outside Inventory. Consume exactly one reserve
        // and start its full clip, keeping any additional copies in the bag.
        if (WeaponAmmo.TryGetValue(tileId, out var ammo) && Inventory.Remove(tileId))
        {
            ammo.CurrentAmmo = ammo.MaxAmmo;
            if (SelectedItem == tileId && !Inventory.Contains(tileId)) SelectedItem = null;
            return;
        }
        Weapons.Remove(tileId);
        WeaponAmmo.Remove(tileId);
        if (SelectedItem == tileId && !Inventory.Contains(tileId)) SelectedItem = null;

        if (SelectedWeapon == tileId)
        {
            if (Weapons.Count > 0)
            {
                CurrentWeaponIndex = Math.Min(CurrentWeaponIndex, Weapons.Count - 1);
                int next = Weapons[CurrentWeaponIndex];
                SelectedWeapon = next == 0 ? null : next;
                Inventory.Remove(next); // transfer its equipped copy out of the bag
            }
            else
            {
                SelectedWeapon = null;
                CurrentWeaponIndex = 0;
            }
        }
        else if (SelectedWeapon.HasValue)
            CurrentWeaponIndex = Weapons.IndexOf(SelectedWeapon.Value);
    }

}

public enum Direction
{
    Up,
    Down,
    Left,
    Right
}
