package knoxward;

import java.nio.charset.StandardCharsets;
import se.krka.kahlua.luaj.compiler.LuaCompiler;
import se.krka.kahlua.vm.JavaFunction;
import se.krka.kahlua.vm.KahluaTable;
import zombie.Lua.LuaManager;

/** The KnoxWard button and window. Loads with the first Lua state, never before the game's own classes. */
public final class Menu {
    private static final int SHOWN = 500;

    private Menu() {}

    public static void luaLoaded() {
        try {
            KahluaTable env = LuaManager.env;
            if (env == null || env.rawget("MainScreen") == null) return;
            Close.watch(Monitor.folder());
            Borderless.watch();
            env.rawset("KnoxWardApi", api());
            String source;
            try (var in = Menu.class.getResourceAsStream("menu.lua")) {
                source = new String(in.readAllBytes(), StandardCharsets.UTF_8);
            }
            LuaManager.caller.protectedCall(LuaManager.thread, LuaCompiler.loadstring(source, "KnoxWard.lua", env));
        } catch (Throwable t) {
            System.out.println("[KnoxWard] The in-game menu could not load: " + t);
        }
    }

    private static KahluaTable api() {
        KahluaTable api = LuaManager.platform.newTable();
        api.rawset("mods", (JavaFunction) (frame, n) -> {
            KahluaTable list = LuaManager.platform.newTable();
            int index = 0;
            for (Monitor.Mod mod : Monitor.mods()) {
                KahluaTable row = LuaManager.platform.newTable();
                row.rawset("id", mod.hash);
                row.rawset("name", mod.name);
                row.rawset("stopped", mod.stopped);
                row.rawset("total", (double) mod.total);
                var last = Monitor.events(mod, 1);
                if (!last.isEmpty()) row.rawset("last", text(last.get(0)));
                list.rawset(++index, row);
            }
            return frame.push(list);
        });
        api.rawset("log", (JavaFunction) (frame, n) -> {
            KahluaTable list = LuaManager.platform.newTable();
            for (Monitor.Mod mod : Monitor.mods()) {
                if (n < 1 || !mod.hash.equals(frame.get(0))) continue;
                int index = 0;
                for (Monitor.Event event : Monitor.events(mod, SHOWN)) list.rawset(++index, text(event));
            }
            return frame.push(list);
        });
        api.rawset("stop", (JavaFunction) (frame, n) -> frame.push(n > 0 && frame.get(0) instanceof String id && Monitor.stop(id)));
        api.rawset("logFile", (JavaFunction) (frame, n) -> frame.push(Monitor.logFile()));
        return api;
    }

    private static String text(Monitor.Event event) {
        return event.clock() + "  " + (event.blocked ? "BLOCKED " : "") + event.action + "  " + event.target
            + (event.count > 1 ? "  (x" + event.count + ")" : "");
    }
}
