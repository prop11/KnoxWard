-- The KnoxWard entry in the main and pause menus, and its window. Runs inside the game's own Lua.
local Api = KnoxWardApi
local PAD = 14

local function fontHeight(font) return getTextManager():getFontHeight(font) end

-- Keeps the end of a long path, which is the part that says what it is
local function fit(text, width)
    local tm = getTextManager()
    if tm:MeasureStringX(UIFont.Small, text) <= width then return text end
    local head, tail = string.sub(text, 1, 26), string.sub(text, 27)
    while #tail > 0 and tm:MeasureStringX(UIFont.Small, head .. "..." .. tail) > width do tail = string.sub(tail, 5) end
    return head .. "..." .. tail
end

-- The controller that is on this menu, if any
local function joypadOn(element)
    local main = JoypadState.getMainMenuJoypad()
    if main and main.focus == element then return main end
    for index = 1, 4 do
        local data = JoypadState.players[index]
        if data and data.focus == element then return data end
    end
    return nil
end

local function moveFocus(from, to)
    local data = joypadOn(from)
    if data then
        data.focus = to
        updateJoypadFocus(data)
    end
end

local Window = ISPanelJoypad:derive("KnoxWardWindow")

function Window:createChildren()
    local small, large = fontHeight(UIFont.Small), fontHeight(UIFont.Large)
    local top = PAD * 2 + large + small
    local button = small + 12
    local listHeight = math.floor((self.height - top - button - PAD * 4 - small) * 0.42)

    self.mods = ISScrollingListBox:new(PAD, top, self.width - PAD * 2, listHeight)
    self.mods:initialise()
    self.mods:instantiate()
    self.mods.itemheight = small * 2 + 12
    self.mods.font = UIFont.Small
    self.mods.doDrawItem = Window.drawMod
    self.mods.drawBorder = true
    self.mods:setOnMouseDownFunction(self, Window.pick)
    self:addChild(self.mods)

    self.logY = self.mods:getBottom() + PAD + small + 6
    self.log = ISScrollingListBox:new(PAD, self.logY, self.width - PAD * 2, self.height - self.logY - button - PAD * 2)
    self.log:initialise()
    self.log:instantiate()
    self.log.itemheight = small + 6
    self.log.font = UIFont.Small
    self.log.doDrawItem = Window.drawEvent
    self.log.drawBorder = true
    self:addChild(self.log)

    local y = self.height - button - PAD
    self.stop = ISButton:new(PAD, y, 190, button, "Emergency stop", self, Window.askStop)
    self.stop:initialise()
    self.stop.borderColor = { r = 0.9, g = 0.25, b = 0.2, a = 1 }
    self.stop.backgroundColor = { r = 0.45, g = 0.08, b = 0.06, a = 1 }
    self:addChild(self.stop)
    self.back = ISButton:new(self.width - PAD - 120, y, 120, button, "Close", self, Window.close)
    self.back:initialise()
    self:addChild(self.back)
    self:refresh()
end

function Window:refresh()
    local keep, scroll = self.selected, self.mods:getYScroll()
    self.mods:clear()
    for index, mod in ipairs(Api.mods()) do
        self.mods:addItem(mod.name, mod)
        if mod.id == keep then self.mods.selected = index end
    end
    self.mods:setYScroll(scroll)
    local row = self.mods.items[self.mods.selected]
    self:pick(row and row.item)
    self.refreshAt = getTimestampMs() + 1000
end

function Window:pick(mod)
    self.selected, self.current = mod and mod.id, mod
    local key = mod and (mod.id .. mod.total)
    if key ~= self.logKey then
        local scroll = mod and self.logFor == mod.id and self.log:getYScroll() or 0
        self.log:clear()
        if mod then
            for _, line in ipairs(Api.log(mod.id)) do self.log:addItem(line, line) end
        end
        self.log.selected = -1
        self.log:setYScroll(scroll)
        self.logKey, self.logFor = key, mod and mod.id
    end
    self.stop:setEnable(mod ~= nil and not mod.stopped)
    self.stop:setTitle(mod ~= nil and mod.stopped and "Stopped" or "Emergency stop")
end

function Window.drawMod(list, y, item)
    local small, mod = fontHeight(UIFont.Small), item.item
    item.height = item.height or list.itemheight
    if list.selected == item.index then list:drawRect(0, y, list:getWidth(), item.height - 1, 0.35, 0.35, 0.5, 0.65) end
    local r, g, b = 1, 1, 1
    if mod.stopped then r, g, b = 1, 0.4, 0.35 end
    list:drawText(mod.name .. (mod.stopped and "  (stopped)" or ""), 10, y + 4, r, g, b, 1, UIFont.Small)
    local last = mod.last and ("Last access: " .. mod.last) or "No access yet"
    list:drawText(fit(last, list:getWidth() - 40), 10, y + 6 + small, 0.65, 0.7, 0.75, 1, UIFont.Small)
    return y + item.height
end

function Window.drawEvent(list, y, item)
    item.height = item.height or list.itemheight
    if y + list:getYScroll() + item.height >= 0 and y + list:getYScroll() < list.height then
        local r, g, b = 0.85, 0.88, 0.9
        if string.find(item.text, "BLOCKED", 1, true) then r, g, b = 1, 0.4, 0.35 end
        list:drawText(fit(item.text, list:getWidth() - 40), 10, y + 3, r, g, b, 1, UIFont.Small)
    end
    return y + item.height
end

function Window:askStop()
    local mod = self.current
    if mod == nil or mod.stopped or self.modal then return end
    local text = "Stop " .. mod.name .. "?\n\nFrom now on it can't use files, the internet or other programs, and KnoxWard won't load it next time."
        .. "\nIts code stays in memory until you restart the game, so save and restart when you can."
    local modal = ISModalDialog:new(0, 0, 420, 180, text, true, self, Window.onStop, nil, mod.id)
    modal:initialise()
    modal:setX((getCore():getScreenWidth() - modal:getWidth()) / 2)
    modal:setY((getCore():getScreenHeight() - modal:getHeight()) / 2)
    modal:addToUIManager()
    modal:setAlwaysOnTop(true)
    self.modal = modal
    moveFocus(self, modal)
end

function Window:onStop(button, id)
    moveFocus(self.modal, self)
    self.modal = nil
    if button.internal == "YES" then
        Api.stop(id)
        self:refresh()
    end
end

function Window:prerender()
    ISPanelJoypad.prerender(self)
    if getTimestampMs() >= self.refreshAt then self:refresh() end
    self:drawText("KnoxWard", PAD, PAD, 0.82, 0.98, 0.5, 1, UIFont.Large)
    self:drawText("Java mods in this game and what they have used", PAD, PAD + fontHeight(UIFont.Large) + 2, 0.7, 0.75, 0.8, 1, UIFont.Small)
    self:drawText(fit("Full log: " .. Api.logFile(), self.width - PAD * 2), PAD, self.logY - fontHeight(UIFont.Small) - 4, 0.7, 0.75, 0.8, 1, UIFont.Small)
end

function Window:close()
    if self.modal then
        self.modal:removeFromUIManager()
        self.modal = nil
    end
    moveFocus(self, MainScreen.instance)
    self:setVisible(false)
    self:removeFromUIManager()
    if MainScreen.knoxWard == self then MainScreen.knoxWard = nil end
end

function Window:onJoypadDown(button)
    if button == Joypad.BButton then self:close() end
    if button == Joypad.XButton then self:askStop() end
end

function Window:onJoypadDirUp() self:step(-1) end
function Window:onJoypadDirDown() self:step(1) end

function Window:step(by)
    local row = self.mods.items[self.mods.selected + by]
    if row then
        self.mods.selected = self.mods.selected + by
        self:pick(row.item)
    end
end

local function open()
    if MainScreen.knoxWard then MainScreen.knoxWard:close() end
    local sw, sh = getCore():getScreenWidth(), getCore():getScreenHeight()
    local w, h = math.min(1000, sw - 40), math.min(760, sh - 40)
    local window = Window:new((sw - w) / 2, (sh - h) / 2, w, h)
    window.backgroundColor = { r = 0.05, g = 0.07, b = 0.1, a = 0.97 }
    window.borderColor = { r = 0.35, g = 0.45, b = 0.55, a = 1 }
    window:initialise()
    window:addToUIManager()
    window:setAlwaysOnTop(true)
    MainScreen.knoxWard = window
    moveFocus(MainScreen.instance, window)
end

-- Goes in under Options, and everything below moves down a row
local function addOption(screen)
    local anchor = screen.optionsOption
    if anchor == nil or screen.knoxWardOption then return end
    local y, height = anchor:getBottom(), anchor:getHeight()
    for _, child in pairs(screen.bottomPanel:getChildren()) do
        if child.Type == "ISLabel" and child:getY() >= y then child:setY(child:getY() + height) end
    end
    local option = ISLabel:new(anchor:getX(), y, height, "KNOXWARD", 1, 1, 1, 1, UIFont.Large, true)
    option.internal = "KNOXWARD"
    option:initialise()
    screen.bottomPanel:addChild(option)
    option:setWidth(anchor:getWidth())
    option.onMouseDown = MainScreen.onMenuItemMouseDownMainMenu
    option.fade = UITransition.new()
    option.fade:setFadeIn(false)
    option.prerender = MainScreen.prerenderBottomPanelLabel
    screen.bottomPanel:setHeight(screen.bottomPanel:getHeight() + height)
    screen.knoxWardOption = option
end

local instantiate = MainScreen.instantiate
function MainScreen:instantiate()
    instantiate(self)
    addOption(self)
end

-- The multiplayer pause menu lays its entries out again on every frame
local render = MainScreen.render
function MainScreen:render()
    render(self)
    local option = self.knoxWardOption
    if option and self.inGame and isClient() then
        option:setY(self.optionsOption:getBottom())
        self.exitOption:setY(self.exitOption:getY() + option:getHeight())
        self.quitToDesktopOption:setY(self.quitToDesktopOption:getY() + option:getHeight())
        self.bottomPanel:setHeight(self.quitToDesktopOption:getBottom())
    end
end

local gainFocus = MainScreen.onGainJoypadFocus
function MainScreen:onGainJoypadFocus(joypadData)
    gainFocus(self, joypadData)
    if self.knoxWardOption == nil then return end
    self.knoxWardOption:setJoypadFocused(false)
    for index, row in ipairs(self.joypadButtonsY) do
        if row[1] == self.optionsOption then
            table.insert(self.joypadButtonsY, index + 1, { self.knoxWardOption })
            if self.joypadIndexY and self.joypadIndexY > index then self.joypadIndexY = self.joypadIndexY + 1 end
            break
        end
    end
end

local click = MainScreen.onMenuItemMouseDownMainMenu
MainScreen.onMenuItemMouseDownMainMenu = function(item, x, y)
    if item.internal == "KNOXWARD" then
        getSoundManager():playUISound("UIActivateMainMenuItem")
        open()
        return
    end
    return click(item, x, y)
end

local leave = MainScreen.onReturnToGame
function MainScreen:onReturnToGame()
    if MainScreen.knoxWard then MainScreen.knoxWard:close() end
    return leave(self)
end
