package knoxward;

import java.lang.classfile.ClassFile;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import se.krka.kahlua.j2se.J2SEPlatform;
import se.krka.kahlua.luaj.compiler.LuaCompiler;
import se.krka.kahlua.vm.KahluaTable;
import se.krka.kahlua.vm.KahluaThread;

/** Checks the patch to the game's LuaManager and runs menu.lua in the game's Lua engine with stand-ins for its screens. */
public final class MenuCheck {
    public static void main(String[] args) throws Exception {
        byte[] stock;
        try (var in = MenuCheck.class.getResourceAsStream("/zombie/Lua/LuaManager.class")) {
            stock = in.readAllBytes();
        }
        byte[] patched = new Agent().patch("zombie/Lua/LuaManager", stock);
        if (Arrays.equals(stock, patched)) throw new AssertionError("LuaManager was not patched");
        var errors = ClassFile.of().verify(patched);
        if (!errors.isEmpty()) throw new AssertionError("LuaManager does not verify: " + errors.get(0));

        J2SEPlatform platform = J2SEPlatform.getInstance();
        KahluaTable env = platform.newEnvironment();
        KahluaThread lua = new KahluaThread(platform, env);
        lua.debugOwnerThread = Thread.currentThread();
        run(lua, env, STUBS, "stubs");
        run(lua, env, Files.readString(Path.of(args[0])), "KnoxWard.lua");
        run(lua, env, TEST, "test");
        System.out.println("PASS LuaManager patch verifies; the menu entry, its window and the emergency stop run in the game's Lua engine");
        System.exit(0);
    }

    private static void run(KahluaThread lua, KahluaTable env, String code, String name) throws Exception {
        Object[] result = lua.pcall(LuaCompiler.loadstring(code, name, env), new Object[0]);
        if (!Boolean.TRUE.equals(result[0])) {
            System.out.println("FAIL " + name + ": " + Arrays.toString(result));
            System.exit(1);
        }
    }

    private static final String STUBS = """
        Element = { Type = "Element" }
        Element.__index = Element
        function Element:derive(type) local o = {} setmetatable(o, self) self.__index = self o.Type = type return o end
        function Element:new(x, y, w, h)
            local o = { x = x, y = y, width = w, height = h, children = {}, scroll = 0, visible = true }
            setmetatable(o, self) self.__index = self
            return o
        end
        function Element:initialise() end
        function Element:instantiate() self:createChildren() self.made = true end
        function Element:createChildren() end
        function Element:addToUIManager() if not self.made then self:instantiate() end self.shown = true end
        function Element:removeFromUIManager() self.shown = false end
        function Element:addChild(c) if not c.made then c:instantiate() end self.children[#self.children + 1] = c end
        function Element:getChildren() return self.children end
        function Element:getX() return self.x end
        function Element:getY() return self.y end
        function Element:setX(v) self.x = v end
        function Element:setY(v) self.y = v end
        function Element:getWidth() return self.width end
        function Element:setWidth(v) self.width = v end
        function Element:getHeight() return self.height end
        function Element:setHeight(v) self.height = v end
        function Element:getBottom() return self.y + self.height end
        function Element:setVisible(v) self.visible = v end
        function Element:setAlwaysOnTop() end
        function Element:getYScroll() return self.scroll end
        function Element:setYScroll(v) self.scroll = v end
        function Element:setJoypadFocused(v) self.focused = v end
        function Element:drawText(text) assert(type(text) == "string") end
        function Element:drawRect() end
        function Element:prerender() end
        ISPanelJoypad = Element:derive("ISPanelJoypad")
        ISLabel = Element:derive("ISLabel")
        function ISLabel:new(x, y, h, text) local o = Element.new(self, x, y, 100, h) o.text = text return o end
        ISScrollingListBox = Element:derive("ISScrollingListBox")
        function ISScrollingListBox:clear() self.items, self.selected = {}, 1 end
        function ISScrollingListBox:instantiate() self:clear() self.made = true end
        function ISScrollingListBox:addItem(text, item) self.items[#self.items + 1] = { text = text, item = item, index = #self.items + 1 } end
        function ISScrollingListBox:setOnMouseDownFunction(target, fn) self.target, self.fn = target, fn end
        ISButton = Element:derive("ISButton")
        function ISButton:new(x, y, w, h, title, target, fn) local o = Element.new(self, x, y, w, h) o.title, o.target, o.fn = title, target, fn return o end
        function ISButton:setEnable(v) self.enabled = v end
        function ISButton:setTitle(v) self.title = v end
        ISModalDialog = Element:derive("ISModalDialog")
        function ISModalDialog:new(x, y, w, h, text, yesno, target, fn, player, param)
            local o = Element.new(self, x, y, w, h) o.target, o.fn, o.param = target, fn, param lastModal = o return o
        end
        UIFont = { Small = 1, Large = 2 }
        Joypad = { AButton = 1, BButton = 2, XButton = 3 }
        JoypadState = { players = {}, getMainMenuJoypad = function() return pad end }
        function updateJoypadFocus(data) data.lastfocus = data.focus end
        UITransition = { new = function() return { setFadeIn = function() end } end }
        local tm = { getFontHeight = function(self, font) return font * 16 end, MeasureStringX = function(self, font, text) return #text * 7 end }
        function getTextManager() return tm end
        function getCore() return { getScreenWidth = function() return 1920 end, getScreenHeight = function() return 1080 end } end
        function getSoundManager() return { playUISound = function() end } end
        now = 1000
        function getTimestampMs() return now end
        function isClient() return client end
        stopped = {}
        local long = "C:/Users/someone/Zomboid/" .. string.rep("folder/", 60) .. "file.txt"
        KnoxWardApi = {
            mods = function() return { { id = "a", name = "Quiet Mod", stopped = false, total = 0 },
                { id = "b", name = "Busy Mod", stopped = stopped.b == true, total = 2, last = "12:00:00  write  " .. long } } end,
            log = function(id) if id == "b" then return { "12:00:00  write  " .. long, "12:00:01  BLOCKED read  x" } end return {} end,
            stop = function(id) stopped[id] = true return true end,
            logFile = function() return long end,
        }
        MainScreen = Element:derive("MainScreen")
        function MainScreen:instantiate()
            MainScreen.instance, self.made = self, true
            self.bottomPanel = Element:new(0, 0, 400, 200)
            self.optionsOption = ISLabel:new(0, 40, 40, "OPTIONS")
            self.exitOption = ISLabel:new(0, 96, 40, "EXIT")
            self.quitToDesktopOption = ISLabel:new(0, 136, 40, "QUIT")
            for _, o in ipairs({ self.optionsOption, self.exitOption, self.quitToDesktopOption }) do self.bottomPanel:addChild(o) end
        end
        function MainScreen:render()
            if client then self.exitOption:setY(96) self.quitToDesktopOption:setY(136) end
        end
        function MainScreen:prerenderBottomPanelLabel() end
        function MainScreen:onGainJoypadFocus()
            self.joypadButtonsY = { { self.optionsOption }, { self.exitOption } }
            self.joypadIndexY = 2
        end
        function MainScreen:onReturnToGame() self.left = true end
        MainScreen.onMenuItemMouseDownMainMenu = function(item) clicked = item.internal or item.text end
        """;

    private static final String TEST = """
        local screen = MainScreen:new(0, 0, 1920, 1080)
        screen:instantiate()
        local option = screen.knoxWardOption
        assert(option and option.y == 80 and screen.exitOption.y == 136 and screen.quitToDesktopOption.y == 176, "menu rows")
        client, screen.inGame = true, true
        for _ = 1, 3 do screen:render() end
        assert(option.y == 80 and screen.exitOption.y == 136 and screen.quitToDesktopOption.y == 176, "multiplayer pause menu rows")
        client = false
        screen:onGainJoypadFocus({})
        assert(screen.joypadButtonsY[2][1] == option and screen.joypadIndexY == 3, "controller order")
        MainScreen.onMenuItemMouseDownMainMenu({ text = "EXIT" })
        assert(clicked == "EXIT", "other entries still work")

        pad = { focus = screen }
        option.onMouseDown(option, 0, 0)
        local window = MainScreen.knoxWard
        assert(window and window.shown and pad.focus == window, "window opens")
        assert(#window.mods.items == 2, "mod list")
        window:onJoypadDirDown()
        assert(window.current.id == "b" and #window.log.items == 2, "log of the picked mod")
        window:prerender()
        for _, item in ipairs(window.mods.items) do window.mods.doDrawItem(window.mods, 0, item) end
        for _, item in ipairs(window.log.items) do window.log.doDrawItem(window.log, 0, item) end
        now = now + 5000
        window:prerender()
        assert(window.current.id == "b", "selection survives a refresh")
        window.stop.fn(window)
        assert(lastModal and pad.focus == lastModal and not stopped.b, "asks before stopping")
        lastModal.fn(lastModal.target, { internal = "NO" }, lastModal.param)
        assert(not stopped.b, "No means no")
        window:onJoypadDown(Joypad.XButton)
        lastModal.fn(lastModal.target, { internal = "YES" }, lastModal.param)
        assert(stopped.b and window.stop.title == "Stopped" and not window.stop.enabled, "stopped")
        screen:onReturnToGame()
        assert(screen.left and MainScreen.knoxWard == nil and not window.shown and pad.focus == screen, "closes with the pause menu")
        """;
}
