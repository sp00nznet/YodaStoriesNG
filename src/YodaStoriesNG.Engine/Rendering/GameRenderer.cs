using Hexa.NET.SDL2;
using YodaStoriesNG.Engine;
using YodaStoriesNG.Engine.Data;
using YodaStoriesNG.Engine.Game;
using YodaStoriesNG.Engine.UI;

namespace YodaStoriesNG.Engine.Rendering;

/// <summary>
/// SDL2-based renderer for the game.
/// </summary>
public unsafe class GameRenderer : IDisposable
{
    // SDL init flags
    private const uint SDL_INIT_VIDEO = 0x00000020;
    private const uint SDL_INIT_AUDIO = 0x00000010;
    private const int SDL_WINDOWPOS_CENTERED = 0x2FFF0000;

    private SDLWindow* _window;
    private SDLRenderer* _renderer;
    private SDLTexture* _tileAtlas;
    private int _atlasWidth;
    private int _atlasHeight;
    private int _tilesPerRow;

    private GameData _gameData;
    private readonly TileRenderer _tileRenderer;
    private readonly BitmapFont _font;

    // Palette animation support
    private HashSet<int> _animatedTileIds = new();
    private uint[] _atlasPixels = Array.Empty<uint>();

    // Screen dimensions - Widescreen layout with HUD on right side
    public const int ViewportTilesX = 9;
    public const int ViewportTilesY = 9;
    public const int Scale = 2; // 2x scaling for better visibility
    public const int GameAreaWidth = ViewportTilesX * Tile.Width * Scale;  // 576 pixels
    public const int GameAreaHeight = ViewportTilesY * Tile.Height * Scale; // 576 pixels
    public const int SidebarWidth = 220; // HUD sidebar on right
    public const int WindowWidth = GameAreaWidth + SidebarWidth;  // 796 pixels wide
    public const int WindowHeight = GameAreaHeight; // 576 pixels tall (no bottom HUD)

    /// <summary>
    /// Rows reserved above the game for the in-engine menu bar. Windows draws a real OS menu
    /// outside the client area and so reserves nothing; Linux and macOS get UI.MenuBar drawn
    /// into this strip, which is what keeps it off the top row of tiles.
    /// </summary>
    public static int MenuBarHeight { get; private set; } = OperatingSystem.IsWindows() ? 0 : UI.MenuBar.Height;

    /// <summary>
    /// Collapses or restores the strip the in-engine menu bar lives in, resizing the window
    /// so the game keeps its size. Windows reserves no strip, but adding or removing its menu
    /// takes rows from the client area, so the window is refitted there too.
    /// </summary>
    public void SetMenuBarStrip(bool visible)
    {
        MenuBarHeight = visible && !OperatingSystem.IsWindows() ? UI.MenuBar.Height : 0;
        SetWindowScale(_currentScale);
    }

    /// <summary>The whole logical window: the game area plus whatever the menu bar reserves.</summary>
    public static int LogicalHeight => WindowHeight + MenuBarHeight;

    // Legacy constants for portrait mode (preserved for future use)
    // public const int PortraitWindowWidth = ViewportTilesX * Tile.Width * Scale;
    // public const int PortraitWindowHeight = ViewportTilesY * Tile.Height * Scale + 100 * Scale;

    public bool IsInitialized => _window != null;

    public BitmapFont GetFont() => _font;
    public SDLRenderer* GetRenderer() => _renderer;
    public uint GetWindowID() => _window != null ? SDL.GetWindowID(_window) : 0;
    public SDLWindow* GetWindow() => _window;

    private int _currentScale = 2;

    /// <summary>Where the game sits in the logical window: (0,0) unless fullscreen centres it.</summary>
    public static int OffsetX { get; private set; }
    public static int OffsetY { get; private set; }

    public bool IsFullscreen { get; private set; }
    private (int W, int H) _fittedTo;

    // Inventory scroll state
    private int _inventoryScrollOffset = 0;
    public int InventoryScrollOffset
    {
        get => _inventoryScrollOffset;
        set => _inventoryScrollOffset = Math.Max(0, value);
    }
    public const int InventoryVisibleSlots = 32;
    public const int InventoryMaxItems = 100;

    /// <summary>
    /// Scrolls the inventory up (towards index 0).
    /// </summary>
    public void ScrollInventoryUp(int amount = 4)
    {
        _inventoryScrollOffset = Math.Max(0, _inventoryScrollOffset - amount);
    }

    /// <summary>
    /// Scrolls the inventory down (towards higher indices).
    /// </summary>
    public void ScrollInventoryDown(int inventoryCount, int amount = 4)
    {
        // Calculate actual visible slots dynamically (same formula as RenderHUD)
        int gridStartY = 15 + 18 + 45 + 18 + (Tile.Width * Scale) + 15 + 16;  // Approximate start Y
        int slotSize = 48;
        int slotPadding = 2;
        int availableHeight = WindowHeight - gridStartY - 10;
        int gridRows = availableHeight / (slotSize + slotPadding);
        int visibleSlots = gridRows * 4;  // 4 columns

        int maxScroll = Math.Max(0, inventoryCount - visibleSlots);
        _inventoryScrollOffset = Math.Min(maxScroll, _inventoryScrollOffset + amount);
    }

    /// <summary>
    /// Gets the inventory index for a given slot number (1-based keyboard input).
    /// Returns -1 if the slot is empty or out of range.
    /// </summary>
    public int GetInventoryIndexForSlot(int slotNumber, int inventoryCount)
    {
        // Slots 1-9, 0 map to indices based on scroll offset
        int index = (slotNumber == 0 ? 9 : slotNumber - 1) + _inventoryScrollOffset;
        return index < inventoryCount ? index : -1;
    }

    /// <summary>
    /// Checks if the given game-area coordinates are over the sidebar. SDL already reports the
    /// mouse in logical units (RenderSetLogicalSize), so no pointer code here applies a scale.
    /// </summary>
    public bool IsPointOverSidebar(int x, int y)
    {
        return x >= GameAreaWidth;
    }

    /// <summary>
    /// Gets the inventory slot index at the given screen position.
    /// Returns null if not over an inventory slot.
    /// </summary>
    public int? GetInventorySlotAtPosition(int x, int y, int inventoryCount)
    {
        // Check if over sidebar
        if (x < GameAreaWidth) return null;

        // Inventory grid layout (matches RenderHUD)
        int hudX = GameAreaWidth;
        int slotSize = 48;
        int slotPadding = 2;
        int gridStartX = hudX + 10;

        // Calculate grid start Y (must match RenderHUD layout exactly)
        // Health section: 15 (start) + 18 (label) + 45 (bar) = 78
        // Weapon section: 18 (label) + 64 (slot: 32*2) + 15 (spacing) = 97
        // Inventory header: 16
        int gridStartY = 78 + 97 + 16;  // = 191

        // Check if click is in grid area
        int relX = x - gridStartX;
        int relY = y - gridStartY;

        Console.WriteLine($"GetInventorySlotAtPosition: at=({x},{y}), grid=({gridStartX},{gridStartY}), rel=({relX},{relY})");

        if (relX < 0 || relY < 0) return null;

        // Calculate which cell was clicked
        int col = relX / (slotSize + slotPadding);
        int row = relY / (slotSize + slotPadding);

        if (col >= 4) return null;  // Only 4 columns

        // Calculate slot index with scroll offset
        int slotIndex = (row * 4 + col) + _inventoryScrollOffset;

        Console.WriteLine($"  -> col={col}, row={row}, slotIndex={slotIndex}, inventoryCount={inventoryCount}");

        if (slotIndex >= 0 && slotIndex < inventoryCount)
            return slotIndex;

        return null;
    }

    /// <summary>
    /// Checks if the given screen position is over the weapon slot.
    /// </summary>
    public bool IsPointOverWeaponSlot(int x, int y)
    {
        // Check if over sidebar
        if (x < GameAreaWidth) return false;

        // Weapon slot layout (matches RenderHUD)
        int hudX = GameAreaWidth;
        int weaponSlotX = hudX + 10;
        int weaponSlotY = 15 + 18 + 45 + 18;  // After health section + "WEAPON" label
        int weaponSlotSize = Tile.Width * Scale;  // 32 * 2 = 64

        // Check if click is within weapon slot bounds
        return x >= weaponSlotX && x < weaponSlotX + weaponSlotSize &&
               y >= weaponSlotY && y < weaponSlotY + weaponSlotSize;
    }

    /// <summary>
    /// Renders a dragged item at the current mouse position.
    /// </summary>
    public void RenderDraggedItem(int tileId, int x, int y)
    {
        if (_tileAtlas == null || tileId < 0 || tileId >= _gameData.Tiles.Count)
            return;

        // Center the tile on the cursor
        int drawX = x - Tile.Width / 2;
        int drawY = y - Tile.Height / 2;

        // Render with slight transparency
        SDL.SetTextureAlphaMod(_tileAtlas, 180);
        RenderTile(tileId, drawX, drawY);
        SDL.SetTextureAlphaMod(_tileAtlas, 255);
    }

    /// <summary>
    /// Sets the window scale (1x to 4x).
    /// </summary>
    public void SetWindowScale(int scale)
    {
        if (_window == null || _renderer == null) return;

        bool rescaled = scale != _currentScale;
        _currentScale = scale;
        OffsetX = OffsetY = 0;
        int newWidth = WindowWidth * scale / 2;  // Base is 2x
        int newHeight = LogicalHeight * scale / 2;

        SDL.SetWindowSize(_window, newWidth, newHeight);
        if (rescaled) CentreWindow(newWidth, newHeight);

        // Set logical size so all rendering scales properly
        // The logical size stays at the base resolution, SDL handles the scaling
        SDL.RenderSetLogicalSize(_renderer, WindowWidth, LogicalHeight);

        Console.WriteLine($"Window scale set to {scale}x ({newWidth}x{newHeight}), logical size: {WindowWidth}x{LogicalHeight}");
    }

    /// <summary>
    /// A window grows down and right from its corner, which puts 3x off the bottom of a 1080p
    /// screen. Centre it instead, but never with the title bar above the top edge.
    /// </summary>
    private void CentreWindow(int width, int height)
    {
        SDLRect screen;
        int top = 0, left = 0, bottom = 0, right = 0;
        if (SDL.GetDisplayUsableBounds(SDL.GetWindowDisplayIndex(_window), &screen) != 0) return;
        SDL.GetWindowBordersSize(_window, &top, &left, &bottom, &right); // zeros where unsupported
        SDL.SetWindowPosition(_window,
            screen.X + Math.Max(left, (screen.W - width) / 2),
            screen.Y + Math.Max(top, (screen.H - height + top - bottom) / 2));
    }

    /// <summary>
    /// Enters or leaves borderless fullscreen. The caller restores the window size after
    /// leaving, since the menu bar has to be back first.
    /// </summary>
    public bool SetFullscreen(bool on)
    {
        if (_window == null) return false;
        if (SDL.SetWindowFullscreen(_window, on ? (uint)SDLWindowFlags.FullscreenDesktop : 0) != 0)
        {
            Console.WriteLine($"Could not change fullscreen: {SDL.GetErrorS()}");
            return false;
        }
        IsFullscreen = on;
        _fittedTo = default;
        return true;
    }

    /// <summary>
    /// The largest whole-number art scale that fits a screen, and the logical size that makes
    /// SDL use exactly that scale. SDL derives its scale from whichever axis is tighter, so at
    /// least one axis has to divide evenly; a scale where neither does is skipped.
    /// </summary>
    public static (int Scale, int Width, int Height) FitScreen(int width, int height)
    {
        // The logical layout is drawn at 2x, hence the doubling. No menu bar strip in fullscreen.
        int scale = Math.Max(1, Math.Min(width * 2 / WindowWidth, height * 2 / WindowHeight));
        while (width * 2 % scale != 0 && height * 2 % scale != 0)
            scale--;
        return (scale, width * 2 / scale, height * 2 / scale);
    }

    /// <summary>
    /// Checked every frame: some window managers go fullscreen a few frames after being asked,
    /// and the desktop resolution can change underneath us.
    /// </summary>
    private void FitFullscreen()
    {
        int w, h;
        if (SDL.GetRendererOutputSize(_renderer, &w, &h) != 0 || w <= 0 || h <= 0 || _fittedTo == (w, h)) return;

        _fittedTo = (w, h);
        var fit = FitScreen(w, h);
        OffsetX = Math.Max(0, (fit.Width - WindowWidth) / 2);
        OffsetY = Math.Max(0, (fit.Height - WindowHeight) / 2);
        SDL.RenderSetLogicalSize(_renderer, fit.Width, fit.Height);
        Console.WriteLine($"Fullscreen {w}x{h} at {fit.Scale}x");
    }

    /// <summary>The mouse position in game-area coordinates, for events that do not carry one.</summary>
    public (int X, int Y) GetPointer()
    {
        int x, y;
        float logicalX, logicalY;
        SDL.GetMouseState(&x, &y);
        SDL.RenderWindowToLogical(_renderer, x, y, &logicalX, &logicalY);
        return ((int)logicalX - OffsetX, (int)logicalY - OffsetY - MenuBarHeight);
    }

    /// <summary>
    /// Shifts everything drawn after this call below the menu bar strip, and to the middle of
    /// the screen in fullscreen.
    ///
    /// The whole engine draws in coordinates that assume the window starts at the game area,
    /// and there are far too many of them to teach each one an offset. A viewport moves the
    /// lot in one go, and clips it, so a dropdown opening over the game is the only thing
    /// that ever paints in the reserved rows. No-op in a window on Windows, where nothing is
    /// reserved.
    /// </summary>
    public void BeginGameArea()
    {
        if (_renderer == null) return;
        if (IsFullscreen) FitFullscreen();
        if (MenuBarHeight == 0 && OffsetX == 0 && OffsetY == 0) return;
        var area = new SDLRect { X = OffsetX, Y = OffsetY + MenuBarHeight, W = WindowWidth, H = WindowHeight };
        SDL.RenderSetViewport(_renderer, &area);
    }

    /// <summary>Restores the full window, so the menu bar can draw in the strip it reserved.</summary>
    public void EndGameArea()
    {
        if (_renderer == null || (MenuBarHeight == 0 && OffsetX == 0 && OffsetY == 0)) return;
        SDL.RenderSetViewport(_renderer, null);
    }

    public GameRenderer(GameData gameData)
    {
        _gameData = gameData;
        _tileRenderer = new TileRenderer();
        _font = new BitmapFont();
    }

    /// <summary>
    /// Every window's renderer comes from here. A machine with no GPU-backed driver (a VM,
    /// remote X, a bare Linux box) has no accelerated renderer at all, so fall back to
    /// software rather than refuse to open - the game loop's frame limiter paces it anyway.
    /// </summary>
    public static SDLRenderer* CreateRenderer(SDLWindow* window)
    {
        SDLRenderer* renderer = SDL.CreateRenderer(window, -1,
            (uint)(SDLRendererFlags.Accelerated | SDLRendererFlags.Presentvsync));
        if (renderer != null)
            return renderer;

        Console.WriteLine($"Accelerated renderer unavailable ({SDL.GetErrorS()}), using software");
        return SDL.CreateRenderer(window, -1, (uint)SDLRendererFlags.Software);
    }

    public bool Initialize(string title = "Yoda Stories NG")
    {
        if (SDL.Init(SDL_INIT_VIDEO | SDL_INIT_AUDIO) < 0)
        {
            Console.WriteLine($"SDL_Init failed: {SDL.GetErrorS()}");
            return false;
        }

        _window = SDL.CreateWindow(
            title,
            (int)SDL_WINDOWPOS_CENTERED,
            (int)SDL_WINDOWPOS_CENTERED,
            WindowWidth,
            LogicalHeight,
            (uint)SDLWindowFlags.Shown);

        if (_window == null)
        {
            Console.WriteLine($"SDL_CreateWindow failed: {SDL.GetErrorS()}");
            return false;
        }

        _renderer = CreateRenderer(_window);

        if (_renderer == null)
        {
            Console.WriteLine($"SDL_CreateRenderer failed: {SDL.GetErrorS()}");
            return false;
        }

        // Initialize bitmap font
        if (!_font.Initialize(_renderer))
        {
            Console.WriteLine("Warning: Failed to initialize bitmap font");
        }

        // Set initial logical size for consistent scaling behavior
        SDL.RenderSetLogicalSize(_renderer, WindowWidth, LogicalHeight);

        // Create tile atlas texture
        CreateTileAtlas();

        return true;
    }

    private void CreateTileAtlas()
    {
        if (_gameData.Tiles.Count == 0)
            return;

        // Calculate atlas dimensions (aim for roughly square)
        _tilesPerRow = (int)Math.Ceiling(Math.Sqrt(_gameData.Tiles.Count));
        var tilesPerColumn = (_gameData.Tiles.Count + _tilesPerRow - 1) / _tilesPerRow;
        _atlasWidth = _tilesPerRow * Tile.Width;
        _atlasHeight = tilesPerColumn * Tile.Height;

        // Create pixel buffer and track animated tiles
        _atlasPixels = new uint[_atlasWidth * _atlasHeight];
        _animatedTileIds.Clear();

        for (int tileIndex = 0; tileIndex < _gameData.Tiles.Count; tileIndex++)
        {
            var tile = _gameData.Tiles[tileIndex];
            var tileX = (tileIndex % _tilesPerRow) * Tile.Width;
            var tileY = (tileIndex / _tilesPerRow) * Tile.Height;
            bool hasAnimatedPixel = false;

            for (int py = 0; py < Tile.Height; py++)
            {
                for (int px = 0; px < Tile.Width; px++)
                {
                    var srcIndex = py * Tile.Width + px;
                    var dstIndex = (tileY + py) * _atlasWidth + (tileX + px);
                    var paletteIndex = tile.PixelData[srcIndex];
                    _atlasPixels[dstIndex] = Palette.GetColor(paletteIndex);

                    if (Palette.IsAnimatedIndex(paletteIndex))
                        hasAnimatedPixel = true;
                }
            }

            if (hasAnimatedPixel)
                _animatedTileIds.Add(tileIndex);
        }

        // Create SDL texture with STREAMING access for animated updates
        _tileAtlas = SDL.CreateTexture(
            _renderer,
            (uint)SDLPixelFormatEnum.Argb8888,
            (int)SDLTextureAccess.Streaming,
            _atlasWidth,
            _atlasHeight);

        if (_tileAtlas == null)
        {
            Console.WriteLine($"Failed to create tile atlas: {SDL.GetErrorS()}");
            return;
        }

        // Enable alpha blending
        SDL.SetTextureBlendMode(_tileAtlas, SDLBlendMode.Blend);

        // Upload pixel data
        fixed (uint* pixelPtr = _atlasPixels)
        {
            SDL.UpdateTexture(_tileAtlas, null, pixelPtr, _atlasWidth * 4);
        }

        Console.WriteLine($"Created tile atlas: {_atlasWidth}x{_atlasHeight} ({_gameData.Tiles.Count} tiles, {_animatedTileIds.Count} animated)");
    }

    /// <summary>
    /// Recreates the tile atlas with new game data (for game reload).
    /// </summary>
    public void RecreateTileAtlas(GameData newGameData)
    {
        // Destroy old atlas
        if (_tileAtlas != null)
        {
            SDL.DestroyTexture(_tileAtlas);
            _tileAtlas = null;
        }

        // Update game data reference
        _gameData = newGameData;

        // Create new atlas
        CreateTileAtlas();
    }

    /// <summary>
    /// Refreshes tiles that use animated palette colors.
    /// Call this when Palette.UpdateAnimation() returns true.
    /// </summary>
    public void RefreshAnimatedTiles()
    {
        if (_tileAtlas == null || _animatedTileIds.Count == 0)
            return;

        // Update only tiles that have animated palette indices
        foreach (var tileIndex in _animatedTileIds)
        {
            var tile = _gameData.Tiles[tileIndex];
            var tileX = (tileIndex % _tilesPerRow) * Tile.Width;
            var tileY = (tileIndex / _tilesPerRow) * Tile.Height;

            for (int py = 0; py < Tile.Height; py++)
            {
                for (int px = 0; px < Tile.Width; px++)
                {
                    var srcIndex = py * Tile.Width + px;
                    var dstIndex = (tileY + py) * _atlasWidth + (tileX + px);
                    var paletteIndex = tile.PixelData[srcIndex];
                    _atlasPixels[dstIndex] = Palette.GetColor(paletteIndex);
                }
            }

            // Update just this tile's region in the texture
            var rect = new SDLRect { X = tileX, Y = tileY, W = Tile.Width, H = Tile.Height };
            fixed (uint* pixelPtr = _atlasPixels)
            {
                // Calculate pointer to start of this tile's region
                uint* tilePtr = pixelPtr + (tileY * _atlasWidth + tileX);
                SDL.UpdateTexture(_tileAtlas, &rect, tilePtr, _atlasWidth * 4);
            }
        }
    }

    /// <summary>
    /// Renders a zone at the specified camera offset.
    /// </summary>
    public void RenderZone(Zone zone, double cameraX, double cameraY, Func<int, int, ushort, bool>? isActorTile = null)
    {
        // Clear screen
        SDL.SetRenderDrawColor(_renderer, 0, 0, 0, 255);
        SDL.RenderClear(_renderer);

        // Roofs are drawn after actors so walking underneath does not put the hero on top.
        for (int layer = 0; layer < 2; layer++)
        {
            RenderTileLayer(zone, layer, cameraX, cameraY, isActorTile);
        }

    }

    public void RenderZoneRoof(Zone zone, double cameraX, double cameraY, Func<int, int, ushort, bool>? isActorTile = null) =>
        RenderTileLayer(zone, 2, cameraX, cameraY, isActorTile);

    private void RenderTileLayer(Zone zone, int layer, double cameraX, double cameraY, Func<int, int, ushort, bool>? isActorTile)
    {
        for (int screenY = 0; screenY <= ViewportTilesY; screenY++)
        {
            for (int screenX = 0; screenX <= ViewportTilesX; screenX++)
            {
                var worldX = (int)Math.Floor(cameraX) + screenX;
                var worldY = (int)Math.Floor(cameraY) + screenY;

                if (worldX < 0 || worldX >= zone.Width || worldY < 0 || worldY >= zone.Height)
                    continue;

                var tileId = zone.GetTile(worldX, worldY, layer);
                if (tileId == 0xFFFF || tileId >= _gameData.Tiles.Count)
                    continue;

                // IZAX actors own their sprites; their map placeholders must not remain as ghosts.
                if (layer > 0 && isActorTile?.Invoke(worldX, worldY, tileId) == true)
                    continue;

                var tile = _gameData.Tiles[(int)tileId];

                // Skip fully transparent tiles in upper layers
                if (layer > 0 && !tile.IsTransparent && tile.PixelData[0] == 0)
                    continue;

                var screenPosX = (worldX - cameraX) * Tile.Width * Scale;
                var screenPosY = (worldY - cameraY) * Tile.Height * Scale;
                RenderTile(tileId, screenPosX, screenPosY);
            }
        }
    }

    /// <summary>
    /// Renders a single tile at the specified screen position.
    /// </summary>
    public void RenderTile(int tileId, double x, double y)
    {
        if (_tileAtlas == null || tileId < 0 || tileId >= _gameData.Tiles.Count)
            return;

        // Calculate source rectangle in atlas
        var atlasX = (tileId % _tilesPerRow) * Tile.Width;
        var atlasY = (tileId / _tilesPerRow) * Tile.Height;

        var srcRect = new SDLRect
        {
            X = atlasX,
            Y = atlasY,
            W = Tile.Width,
            H = Tile.Height
        };

        var dstRect = new SDLFRect
        {
            X = (float)x,
            Y = (float)y,
            W = Tile.Width * Scale,
            H = Tile.Height * Scale
        };

        SDL.RenderCopyF(_renderer, _tileAtlas, &srcRect, &dstRect);
    }

    /// <summary>
    /// Renders a sprite (character/object) at the specified world position.
    /// </summary>
    public void RenderSprite(int tileId, double worldX, double worldY, double cameraX, double cameraY)
    {
        var screenX = (worldX - cameraX) * Tile.Width * Scale;
        var screenY = (worldY - cameraY) * Tile.Height * Scale;
        RenderTile(tileId, screenX, screenY);
    }

    /// <summary>
    /// Renders text on screen (placeholder - uses colored rectangles for now).
    /// </summary>
    public void RenderText(string text, int x, int y, byte r = 255, byte g = 255, byte b = 255)
    {
        // TODO: Implement proper text rendering with TTF
        // For now, just draw a placeholder rectangle
        SDL.SetRenderDrawColor(_renderer, r, g, b, 255);
        var rect = new SDLRect { X = x, Y = y, W = text.Length * 8, H = 16 };
        SDL.RenderDrawRect(_renderer, &rect);
    }

    /// <summary>
    /// Renders the HUD (health, inventory, etc.) on the right sidebar.
    /// </summary>
    public void RenderHUD(int health, int maxHealth, List<int> inventory, int? selectedWeapon, int? selectedItem = null, int currentAmmo = -1, int maxAmmo = -1)
    {
        var hudX = GameAreaWidth;  // Right side of game area
        var hudY = 0;

        // Sidebar background
        SDL.SetRenderDrawColor(_renderer, 30, 30, 35, 255);
        var hudRect = new SDLRect { X = hudX, Y = hudY, W = SidebarWidth, H = WindowHeight };
        SDL.RenderFillRect(_renderer, &hudRect);

        // Sidebar border
        SDL.SetRenderDrawColor(_renderer, 80, 80, 100, 255);
        var borderRect = new SDLRect { X = hudX, Y = 0, W = 2, H = WindowHeight };
        SDL.RenderFillRect(_renderer, &borderRect);

        // === HEALTH SECTION (3-life gauge: green -> yellow -> red -> black) ===
        var sectionY = 15;
        int lives = (health + 255) / 256;  // 1-3 lives
        string livesLabel = lives > 1 ? $"HEALTH ({lives} lives)" : "HEALTH";
        _font.RenderText(_renderer, livesLabel, hudX + 10, sectionY, 1, 200, 200, 200, 255);
        sectionY += 18;

        // Health bar background (black = dead)
        SDL.SetRenderDrawColor(_renderer, 20, 20, 20, 255);
        int barWidth = SidebarWidth - 20;
        var healthBg = new SDLRect { X = hudX + 10, Y = sectionY, W = barWidth, H = 24 };
        SDL.RenderFillRect(_renderer, &healthBg);

        // Draw 3-segment color gradient gauge
        // Each segment = 256 HP. Segment 3 = green, Segment 2 = yellow, Segment 1 = red
        if (health > 0)
        {
            float ratio = (float)health / maxHealth;
            int fillWidth = (int)(ratio * barWidth);

            // Determine color based on which life segment we're in
            byte hR, hG, hB;
            if (health > 512)
            {
                // Life 3: Green
                hR = 40; hG = 200; hB = 40;
            }
            else if (health > 256)
            {
                // Life 2: Yellow
                hR = 220; hG = 200; hB = 40;
            }
            else
            {
                // Life 1: Red
                hR = 200; hG = 40; hB = 40;
            }

            SDL.SetRenderDrawColor(_renderer, hR, hG, hB, 255);
            var healthRect = new SDLRect { X = hudX + 10, Y = sectionY, W = fillWidth, H = 24 };
            SDL.RenderFillRect(_renderer, &healthRect);

            // Draw segment dividers at 1/3 and 2/3
            SDL.SetRenderDrawColor(_renderer, 0, 0, 0, 150);
            SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
            int seg1X = hudX + 10 + barWidth / 3;
            int seg2X = hudX + 10 + barWidth * 2 / 3;
            var div1 = new SDLRect { X = seg1X, Y = sectionY, W = 2, H = 24 };
            var div2 = new SDLRect { X = seg2X, Y = sectionY, W = 2, H = 24 };
            SDL.RenderFillRect(_renderer, &div1);
            SDL.RenderFillRect(_renderer, &div2);
        }

        // Health bar border
        SDL.SetRenderDrawColor(_renderer, 100, 100, 100, 255);
        SDL.RenderDrawRect(_renderer, &healthBg);

        // Health text centered
        var healthText = $"{health}/{maxHealth}";
        var textWidth = _font.GetTextWidth(healthText);
        _font.RenderText(_renderer, healthText, hudX + (SidebarWidth - textWidth) / 2, sectionY + 7, 1, 255, 255, 255, 255);

        // === WEAPON SECTION ===
        sectionY += 45;
        _font.RenderText(_renderer, "WEAPON [TAB]", hudX + 10, sectionY, 1, 200, 200, 200, 255);
        sectionY += 18;

        // Weapon slot
        var weaponSlotX = hudX + 10;
        var weaponSlotY = sectionY;
        var weaponSlotSize = Tile.Width * Scale;

        // Weapon slot background
        SDL.SetRenderDrawColor(_renderer, 50, 50, 30, 255);
        var weaponSlotRect = new SDLRect { X = weaponSlotX, Y = weaponSlotY, W = weaponSlotSize, H = weaponSlotSize };
        SDL.RenderFillRect(_renderer, &weaponSlotRect);

        // Weapon slot border (gold)
        SDL.SetRenderDrawColor(_renderer, 200, 180, 50, 255);
        SDL.RenderDrawRect(_renderer, &weaponSlotRect);

        // Weapon tile
        if (selectedWeapon.HasValue && selectedWeapon.Value > 0 && selectedWeapon.Value < _gameData.Tiles.Count)
        {
            RenderTile(selectedWeapon.Value, weaponSlotX, weaponSlotY);

            // Display ammo next to weapon slot
            if (currentAmmo >= 0)
            {
                // Ammo bar background
                int ammoBarX = weaponSlotX + weaponSlotSize + 10;
                int ammoBarY = weaponSlotY + 5;
                int ammoBarWidth = SidebarWidth - weaponSlotSize - 30;
                int ammoBarHeight = 16;

                SDL.SetRenderDrawColor(_renderer, 40, 40, 50, 255);
                var ammoBarBg = new SDLRect { X = ammoBarX, Y = ammoBarY, W = ammoBarWidth, H = ammoBarHeight };
                SDL.RenderFillRect(_renderer, &ammoBarBg);

                // Ammo bar fill
                if (maxAmmo > 0)
                {
                    int fillWidth = (int)((float)currentAmmo / maxAmmo * ammoBarWidth);
                    byte ammoR = currentAmmo > maxAmmo / 3 ? (byte)80 : (byte)200;
                    byte ammoG = currentAmmo > maxAmmo / 3 ? (byte)180 : (byte)80;
                    SDL.SetRenderDrawColor(_renderer, ammoR, ammoG, 80, 255);
                    var ammoFill = new SDLRect { X = ammoBarX, Y = ammoBarY, W = fillWidth, H = ammoBarHeight };
                    SDL.RenderFillRect(_renderer, &ammoFill);
                }

                // Ammo bar border
                SDL.SetRenderDrawColor(_renderer, 100, 100, 120, 255);
                SDL.RenderDrawRect(_renderer, &ammoBarBg);

                // Ammo text
                string ammoText = $"{currentAmmo}/{maxAmmo}";
                _font.RenderText(_renderer, ammoText, ammoBarX + 5, ammoBarY + 3, 1, 220, 220, 220, 255);

                // "AMMO" label below
                _font.RenderText(_renderer, "AMMO", ammoBarX + 5, ammoBarY + ammoBarHeight + 5, 1, 150, 150, 150, 255);
            }
            else
            {
                // Unlimited ammo display
                int ammoTextX = weaponSlotX + weaponSlotSize + 10;
                _font.RenderText(_renderer, "UNLIMITED", ammoTextX, weaponSlotY + 20, 1, 100, 200, 255, 255);
            }
        }
        else
        {
            _font.RenderText(_renderer, "FISTS", weaponSlotX + 8, weaponSlotY + 24, 1, 150, 150, 150, 255);
        }

        // === INVENTORY SECTION ===
        sectionY += weaponSlotSize + 15;

        // Header with item count
        int totalItems = inventory.Count;
        string invHeader = totalItems > 0 ? $"ITEMS ({totalItems})" : "ITEMS";
        _font.RenderText(_renderer, invHeader, hudX + 10, sectionY, 1, 200, 200, 200, 255);

        // Calculate visible slots for scroll calculation (preview)
        int previewGridStartY = sectionY + 16;
        int previewAvailableHeight = WindowHeight - previewGridStartY - 10;
        int previewGridRows = previewAvailableHeight / (48 + 2);  // slotSize + padding
        int previewVisibleSlots = previewGridRows * 4;

        // Scroll indicators
        int maxScroll = Math.Max(0, totalItems - previewVisibleSlots);
        _inventoryScrollOffset = Math.Clamp(_inventoryScrollOffset, 0, maxScroll);
        if (_inventoryScrollOffset > 0)
            _font.RenderText(_renderer, "^", hudX + SidebarWidth - 25, sectionY, 1, 150, 200, 150, 255);
        if (_inventoryScrollOffset < maxScroll)
            _font.RenderText(_renderer, "v", hudX + SidebarWidth - 15, sectionY, 1, 150, 200, 150, 255);

        sectionY += 16;

        // Inventory grid - larger slots (48px), 4 columns, fill available space
        var slotSize = 48;
        var slotPadding = 2;
        var gridStartX = hudX + 10;
        var gridStartY = sectionY;
        var gridCols = 4;

        // Calculate max rows that fit in available space - always show all that fit
        int availableHeight = WindowHeight - gridStartY - 10;
        int gridRows = availableHeight / (slotSize + slotPadding);
        int visibleSlots = gridRows * gridCols;

        for (int slot = 0; slot < visibleSlots; slot++)
        {
            int inventoryIndex = slot + _inventoryScrollOffset;
            var col = slot % gridCols;
            var row = slot / gridCols;
            var slotX = gridStartX + col * (slotSize + slotPadding);
            var slotY = gridStartY + row * (slotSize + slotPadding);

            // Slot background
            SDL.SetRenderDrawColor(_renderer, 40, 40, 45, 255);
            var slotRect = new SDLRect { X = slotX, Y = slotY, W = slotSize, H = slotSize };
            SDL.RenderFillRect(_renderer, &slotRect);

            // Highlight selected item (green border)
            if (selectedItem.HasValue && inventoryIndex < inventory.Count && inventory[inventoryIndex] == selectedItem.Value)
            {
                SDL.SetRenderDrawColor(_renderer, 50, 255, 50, 255);
                var innerRect = new SDLRect { X = slotX - 2, Y = slotY - 2, W = slotSize + 4, H = slotSize + 4 };
                SDL.RenderDrawRect(_renderer, &innerRect);
            }
            else
            {
                SDL.SetRenderDrawColor(_renderer, 80, 80, 90, 255);
            }
            SDL.RenderDrawRect(_renderer, &slotRect);

            // Item tile
            if (inventoryIndex < inventory.Count && inventory[inventoryIndex] > 0 && inventory[inventoryIndex] < _gameData.Tiles.Count)
            {
                // Center the tile in the slot
                var tileX = slotX + (slotSize - Tile.Width) / 2;
                var tileY = slotY + (slotSize - Tile.Height) / 2;
                RenderTileUnscaled(inventory[inventoryIndex], tileX, tileY);
            }
        }

        // Scroll hint at bottom if there are more items than visible
        if (maxScroll > 0)
        {
            int hintY = gridStartY + gridRows * (slotSize + slotPadding) + 2;
            _font.RenderText(_renderer, "Scroll: PgUp/Dn or wheel", hudX + 10, hintY, 1, 100, 100, 120, 255);
        }
    }

    /// <summary>
    /// Renders zone info overlay.
    /// </summary>
    public void RenderZoneInfo(int zoneId, string planetName, int width, int height)
    {
        // Zone info bar at top of game area (not over sidebar)
        SDL.SetRenderDrawColor(_renderer, 0, 0, 0, 180);
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        var infoRect = new SDLRect { X = 0, Y = 0, W = GameAreaWidth, H = 20 };
        SDL.RenderFillRect(_renderer, &infoRect);

        // Planet color indicator
        byte r = 255, g = 255, b = 255;
        switch (planetName.ToLower())
        {
            case "desert": r = 255; g = 200; b = 100; break;  // Tatooine
            case "snow": r = 200; g = 220; b = 255; break;    // Hoth
            case "forest": r = 100; g = 200; b = 100; break;  // Endor
            case "swamp": r = 100; g = 150; b = 100; break;   // Dagobah
        }

        // Draw planet indicator square
        SDL.SetRenderDrawColor(_renderer, r, g, b, 255);
        var planetRect = new SDLRect { X = 5, Y = 5, W = 10, H = 10 };
        SDL.RenderFillRect(_renderer, &planetRect);

        // Draw zone info text
        _font.RenderText(_renderer, $"Zone {zoneId} - {planetName} ({width}x{height})", 20, 6, 1, r, g, b, 255);
    }

    /// <summary>
    /// Renders the bot status indicator.
    /// </summary>
    public void RenderBotStatus(string currentTask)
    {
        // Bot status bar below zone info
        SDL.SetRenderDrawColor(_renderer, 0, 80, 0, 200);
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        var botRect = new SDLRect { X = 0, Y = 22, W = GameAreaWidth, H = 18 };
        SDL.RenderFillRect(_renderer, &botRect);

        // Draw bot indicator
        SDL.SetRenderDrawColor(_renderer, 0, 255, 0, 255);
        var indicatorRect = new SDLRect { X = 5, Y = 26, W = 8, H = 8 };
        SDL.RenderFillRect(_renderer, &indicatorRect);

        // Draw bot status text
        string statusText = $"BOT: {currentTask}";
        if (statusText.Length > 50)
            statusText = statusText.Substring(0, 50) + "...";
        _font.RenderText(_renderer, statusText, 18, 24, 1, 0, 255, 100, 255);
    }

    /// <summary>
    /// Renders highlight boxes at specified world positions.
    /// Used by the script viewer to show referenced positions.
    /// </summary>
    public void RenderHighlights(IReadOnlyList<UI.ScriptHighlight> highlights, double cameraX, double cameraY)
    {
        if (highlights.Count == 0) return;

        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);

        foreach (var h in highlights)
        {
            // Check if within viewport
            if (h.X < cameraX || h.X >= cameraX + ViewportTilesX ||
                h.Y < cameraY || h.Y >= cameraY + ViewportTilesY)
                continue;

            var screenX = (int)((h.X - cameraX) * Tile.Width * Scale);
            var screenY = (int)((h.Y - cameraY) * Tile.Height * Scale);
            var size = Tile.Width * Scale;

            // Color based on highlight type
            byte r = 255, g = 255, b = 255;
            switch (h.Type)
            {
                case UI.HighlightType.Position:
                    r = 0; g = 255; b = 255; // Cyan
                    break;
                case UI.HighlightType.Tile:
                    r = 255; g = 255; b = 0; // Yellow
                    break;
                case UI.HighlightType.Door:
                    r = 0; g = 255; b = 0; // Green
                    break;
                case UI.HighlightType.NPC:
                    r = 255; g = 0; b = 255; // Magenta
                    break;
                case UI.HighlightType.Item:
                    r = 255; g = 150; b = 0; // Orange
                    break;
                case UI.HighlightType.Trigger:
                    r = 100; g = 150; b = 255; // Blue
                    break;
            }

            // Draw pulsing highlight box
            var pulse = (byte)(150 + (int)(50 * Math.Sin(DateTime.Now.Ticks / 1000000.0)));

            // Outer glow
            SDL.SetRenderDrawColor(_renderer, r, g, b, (byte)(pulse / 3));
            var outerRect = new SDLRect { X = screenX - 4, Y = screenY - 4, W = size + 8, H = size + 8 };
            SDL.RenderFillRect(_renderer, &outerRect);

            // Border
            SDL.SetRenderDrawColor(_renderer, r, g, b, pulse);
            var rect = new SDLRect { X = screenX, Y = screenY, W = size, H = size };
            SDL.RenderDrawRect(_renderer, &rect);

            // Inner border
            var innerRect = new SDLRect { X = screenX + 2, Y = screenY + 2, W = size - 4, H = size - 4 };
            SDL.RenderDrawRect(_renderer, &innerRect);

            // Draw label if there's room
            if (!string.IsNullOrEmpty(h.Label))
            {
                SDL.SetRenderDrawColor(_renderer, 0, 0, 0, 180);
                var labelBg = new SDLRect { X = screenX, Y = screenY - 12, W = h.Label.Length * 8 + 4, H = 12 };
                SDL.RenderFillRect(_renderer, &labelBg);
                _font.RenderText(_renderer, h.Label, screenX + 2, screenY - 10, 1, r, g, b, 255);
            }
        }
    }

    /// <summary>
    /// Renders a screen overlay for damage/attack feedback.
    /// </summary>
    public void RenderDamageOverlay(double intensity)
    {
        if (intensity <= 0)
            return;

        var alpha = (byte)(intensity * 100);
        SDL.SetRenderDrawColor(_renderer, 255, 0, 0, alpha);
        var gameArea = new SDLRect { X = 0, Y = 0, W = GameAreaWidth, H = GameAreaHeight };
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        SDL.RenderFillRect(_renderer, &gameArea);
    }

    /// <summary>
    /// Renders a screen overlay for attack feedback.
    /// </summary>
    public void RenderAttackOverlay(double intensity)
    {
        if (intensity <= 0)
            return;

        var alpha = (byte)(intensity * 80);
        SDL.SetRenderDrawColor(_renderer, 255, 255, 0, alpha);
        var gameArea = new SDLRect { X = 0, Y = 0, W = GameAreaWidth, H = GameAreaHeight };
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        SDL.RenderFillRect(_renderer, &gameArea);
    }

    /// <summary>
    /// Renders a melee slash effect.
    /// </summary>
    public void RenderMeleeSlash(int playerScreenX, int playerScreenY, int direction, double progress)
    {
        // Calculate slash position based on direction
        int offsetX = 0, offsetY = 0;

        // Direction: 0=Up, 1=Down, 2=Left, 3=Right
        switch (direction)
        {
            case 0: offsetY = -Tile.Height * Scale / 2; break;
            case 1: offsetY = Tile.Height * Scale / 2; break;
            case 2: offsetX = -Tile.Width * Scale / 2; break;
            case 3: offsetX = Tile.Width * Scale / 2; break;
        }

        // Animate the slash - it expands then fades
        var slashProgress = 1.0 - progress;  // 0 to 1
        var alpha = (byte)((1.0 - slashProgress) * 255);
        var size = (int)(8 + slashProgress * 24);

        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);

        // Draw lightsaber-like slash (green/cyan color)
        SDL.SetRenderDrawColor(_renderer, 100, 255, 150, alpha);

        var centerX = playerScreenX + Tile.Width * Scale / 2 + offsetX;
        var centerY = playerScreenY + Tile.Height * Scale / 2 + offsetY;

        // Draw slash line based on direction
        if (direction == 0 || direction == 1)
        {
            // Vertical slash - horizontal swing
            var slashRect = new SDLRect
            {
                X = centerX - size / 2,
                Y = centerY - 4,
                W = size,
                H = 8
            };
            SDL.RenderFillRect(_renderer, &slashRect);
        }
        else
        {
            // Horizontal slash - vertical swing
            var slashRect = new SDLRect
            {
                X = centerX - 4,
                Y = centerY - size / 2,
                W = 8,
                H = size
            };
            SDL.RenderFillRect(_renderer, &slashRect);
        }

        // Draw glow effect
        SDL.SetRenderDrawColor(_renderer, 200, 255, 200, (byte)(alpha / 2));
        var glowRect = new SDLRect
        {
            X = centerX - size / 2 - 2,
            Y = centerY - size / 2 - 2,
            W = size + 4,
            H = size + 4
        };
        SDL.RenderDrawRect(_renderer, &glowRect);
    }

    /// <summary>
    /// Renders a projectile (blaster bolt).
    /// </summary>
    public void RenderProjectile(int screenX, int screenY, Game.ProjectileType type)
    {
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);

        // Draw blaster bolt (red/orange)
        byte r = 255, g = 100, b = 50;
        if (type == Game.ProjectileType.HeavyBlaster)
        {
            g = 50; b = 150;  // More purple for heavy
        }

        // Core
        SDL.SetRenderDrawColor(_renderer, 255, 255, 200, 255);
        var coreRect = new SDLRect { X = screenX + 12, Y = screenY + 12, W = 8, H = 8 };
        SDL.RenderFillRect(_renderer, &coreRect);

        // Glow
        SDL.SetRenderDrawColor(_renderer, r, g, b, 180);
        var glowRect = new SDLRect { X = screenX + 8, Y = screenY + 8, W = 16, H = 16 };
        SDL.RenderFillRect(_renderer, &glowRect);

        // Outer glow
        SDL.SetRenderDrawColor(_renderer, r, g, b, 80);
        var outerRect = new SDLRect { X = screenX + 4, Y = screenY + 4, W = 24, H = 24 };
        SDL.RenderDrawRect(_renderer, &outerRect);
    }

    private void RenderTileUnscaled(int tileId, int x, int y)
    {
        if (_tileAtlas == null || tileId < 0 || tileId >= _gameData.Tiles.Count)
            return;

        var atlasX = (tileId % _tilesPerRow) * Tile.Width;
        var atlasY = (tileId / _tilesPerRow) * Tile.Height;

        var srcRect = new SDLRect { X = atlasX, Y = atlasY, W = Tile.Width, H = Tile.Height };
        var dstRect = new SDLRect { X = x, Y = y, W = Tile.Width, H = Tile.Height };

        SDL.RenderCopy(_renderer, _tileAtlas, &srcRect, &dstRect);
    }

    /// <summary>
    /// Presents the rendered frame.
    /// </summary>
    public void Present()
    {
        Dev.Capture.Flush(_renderer, "game");
        SDL.RenderPresent(_renderer);
    }

    /// <summary>
    /// Renders a debug overlay with tabbed content.
    /// </summary>
    public void RenderDebugOverlay(string[] tabs, int currentTab, List<string> lines, int scrollOffset)
    {
        // Semi-transparent background
        int panelX = 20, panelY = 20;
        int panelWidth = WindowWidth - 40;
        int panelHeight = WindowHeight - 40;

        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        SDL.SetRenderDrawColor(_renderer, 0, 0, 0, 220);
        var bgRect = new SDLRect { X = panelX, Y = panelY, W = panelWidth, H = panelHeight };
        SDL.RenderFillRect(_renderer, &bgRect);

        // Border
        SDL.SetRenderDrawColor(_renderer, 0, 200, 0, 255);
        SDL.RenderDrawRect(_renderer, &bgRect);

        // Tabs
        int tabWidth = panelWidth / tabs.Length;
        for (int i = 0; i < tabs.Length; i++)
        {
            var tabRect = new SDLRect { X = panelX + i * tabWidth, Y = panelY, W = tabWidth, H = 20 };

            if (i == currentTab)
            {
                SDL.SetRenderDrawColor(_renderer, 0, 150, 0, 255);
                SDL.RenderFillRect(_renderer, &tabRect);
            }
            SDL.SetRenderDrawColor(_renderer, 0, 200, 0, 255);
            SDL.RenderDrawRect(_renderer, &tabRect);

            // Tab label - use RGB values (scale=1, r, g, b, a)
            if (i == currentTab)
                _font.RenderText(_renderer, tabs[i], panelX + i * tabWidth + 5, panelY + 4, 1, 255, 255, 255, 255);
            else
                _font.RenderText(_renderer, tabs[i], panelX + i * tabWidth + 5, panelY + 4, 1, 0, 255, 0, 255);
        }

        // Content area
        int contentY = panelY + 25;
        int lineHeight = 14;
        int maxLines = (panelHeight - 50) / lineHeight;

        for (int i = 0; i < maxLines && scrollOffset + i < lines.Count; i++)
        {
            var line = lines[scrollOffset + i];
            byte r = 0, g = 255, b = 0;  // Default green

            if (line.StartsWith("===")) { r = 255; g = 255; b = 0; }  // Yellow for headers
            else if (line.StartsWith("  ")) { r = 136; g = 255; b = 136; }  // Light green for indented

            _font.RenderText(_renderer, line, panelX + 10, contentY + i * lineHeight, 1, r, g, b, 255);
        }

        // Scrollbar
        if (lines.Count > maxLines)
        {
            float ratio = (float)scrollOffset / Math.Max(1, lines.Count - maxLines);
            int sbHeight = Math.Max(20, (panelHeight - 50) * maxLines / lines.Count);
            int sbY = contentY + (int)((panelHeight - 50 - sbHeight) * ratio);

            SDL.SetRenderDrawColor(_renderer, 0, 150, 0, 200);
            var sbRect = new SDLRect { X = panelX + panelWidth - 15, Y = sbY, W = 10, H = sbHeight };
            SDL.RenderFillRect(_renderer, &sbRect);
        }

        // Help text
        _font.RenderText(_renderer, "F1:Close  Left/Right:Tabs  Up/Down:Scroll",
            panelX + 10, panelY + panelHeight - 18, 1, 136, 136, 136, 255);
    }

    /// <summary>
    /// Polls for SDL events.
    /// </summary>
    public bool PollEvent(out SDLEvent evt)
    {
        fixed (SDLEvent* evtPtr = &evt)
        {
            return SDL.PollEvent(evtPtr) != 0;
        }
    }

    /// <summary>
    /// Renders game messages on screen.
    /// </summary>
    public void RenderMessages(IReadOnlyList<GameMessage> messages, GameMessage? dialogue)
    {
        // Render regular messages (top-right of game area, not sidebar)
        var messageY = 30;
        foreach (var msg in messages)
        {
            // Skip messages that look like NPC dialogue (leaked from action scripts)
            // Filter: longer messages with dialogue-like text, or any Dialogue type that ended up here
            if (msg.Type == MessageType.Dialogue)
                continue;  // Dialogue messages belong in the dialogue box, not here

            // Also filter Info messages that look like leaked dialogue
            if (msg.Type == MessageType.Info && msg.Text.Length > 40)
            {
                // Contains NPC dialogue patterns
                if (msg.Text.Contains(":") && (msg.Text.Contains("\"") || msg.Text.Contains("?")))
                    continue;
                // Contains mission/Yoda text patterns
                if (msg.Text.Contains("mission") || msg.Text.Contains("Force") ||
                    msg.Text.Contains("you must") || msg.Text.Contains("HYPERSPACE"))
                    continue;
            }

            var alpha = (byte)(Math.Min(1.0, msg.TimeRemaining) * 255);
            RenderMessageBox(msg.Text, GameAreaWidth - 10, messageY, alpha, msg.Type, alignRight: true);
            messageY += 28;
        }

        // Render dialogue box (bottom of game area)
        if (dialogue != null)
        {
            var dialogueY = GameAreaHeight - 70;
            RenderDialogueBox(dialogue.Text, 10, dialogueY);
        }
    }

    private void RenderMessageBox(string text, int x, int y, byte alpha, MessageType type, bool alignRight = false)
    {
        // Calculate text width using font
        var textWidth = _font.GetTextWidth(text);
        var boxWidth = textWidth + 16;
        var boxX = alignRight ? x - boxWidth : x;

        // Background color based on message type
        byte r = 0, g = 0, b = 0;
        switch (type)
        {
            case MessageType.Pickup: r = 0; g = 100; b = 0; break;
            case MessageType.Combat: r = 150; g = 50; b = 0; break;
            case MessageType.System: r = 0; g = 50; b = 150; break;
            default: r = 30; g = 30; b = 30; break;
        }

        // Draw background
        SDL.SetRenderDrawColor(_renderer, r, g, b, (byte)(alpha * 0.8));
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        var bgRect = new SDLRect { X = boxX, Y = y, W = boxWidth, H = 20 };
        SDL.RenderFillRect(_renderer, &bgRect);

        // Draw border
        SDL.SetRenderDrawColor(_renderer, 255, 255, 255, alpha);
        SDL.RenderDrawRect(_renderer, &bgRect);

        // Draw text using bitmap font
        _font.RenderText(_renderer, text, boxX + 8, y + 6, 1, 255, 255, 255, alpha);
    }

    private void RenderDialogueBox(string text, int x, int y)
    {
        var boxWidth = GameAreaWidth - 20;  // Fit within game area only
        var maxCharsPerLine = (boxWidth - 20) / 8;  // 8 pixels per character

        // Word wrap each paragraph on its own. Dialogue carries real line breaks (Indy's
        // briefings are several paragraphs); splitting on spaces alone drew them as glyphs
        // and ran the lines into each other.
        var wrappedLines = new List<string>();
        foreach (var paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (paragraph.Trim().Length == 0)
            {
                if (wrappedLines.Count > 0 && wrappedLines[^1].Length > 0)
                    wrappedLines.Add("");
                continue;
            }

            var currentLine = "";
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (currentLine.Length + word.Length + 1 <= maxCharsPerLine)
                    currentLine += (currentLine.Length > 0 ? " " : "") + word;
                else
                {
                    if (currentLine.Length > 0)
                        wrappedLines.Add(currentLine);
                    currentLine = word;
                }
            }
            if (currentLine.Length > 0)
                wrappedLines.Add(currentLine);
        }
        if (wrappedLines.Count > 0 && wrappedLines[^1].Length == 0)
            wrappedLines.RemoveAt(wrappedLines.Count - 1);

        // Calculate box height based on lines, and grow it upwards so a long speech stays on
        // screen instead of running off the bottom of the game area.
        var boxHeight = Math.Max(40, 16 + wrappedLines.Count * 12 + 16);
        y = Math.Min(y, GameAreaHeight - boxHeight - 10);

        // Draw background
        SDL.SetRenderDrawColor(_renderer, 20, 20, 50, 230);
        SDL.SetRenderDrawBlendMode(_renderer, SDLBlendMode.Blend);
        var bgRect = new SDLRect { X = x, Y = y, W = boxWidth, H = boxHeight };
        SDL.RenderFillRect(_renderer, &bgRect);

        // Draw border
        SDL.SetRenderDrawColor(_renderer, 200, 200, 255, 255);
        SDL.RenderDrawRect(_renderer, &bgRect);

        // Draw inner border
        var innerRect = new SDLRect { X = x + 2, Y = y + 2, W = boxWidth - 4, H = boxHeight - 4 };
        SDL.RenderDrawRect(_renderer, &innerRect);

        // Draw text using bitmap font
        var textY = y + 8;
        foreach (var line in wrappedLines)
        {
            _font.RenderText(_renderer, line, x + 10, textY);
            textY += 12;
        }

        // Draw "Press Space" hint at bottom right
        _font.RenderText(_renderer, "[SPACE]", x + boxWidth - 70, y + boxHeight - 14, 1, 150, 150, 200, 255);
    }

    public void Dispose()
    {
        _font?.Dispose();

        if (_tileAtlas != null)
        {
            SDL.DestroyTexture(_tileAtlas);
            _tileAtlas = null;
        }

        if (_renderer != null)
        {
            SDL.DestroyRenderer(_renderer);
            _renderer = null;
        }

        if (_window != null)
        {
            SDL.DestroyWindow(_window);
            _window = null;
        }

        SDL.Quit();
    }
}
