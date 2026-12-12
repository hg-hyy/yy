// Electrical 十字光标 

(function initCadCrosshair() {
    const crossSvg = document.getElementById("crosshair-svg");
    const lineH = document.getElementById("crosshair-h");
    const lineV = document.getElementById("crosshair-v");
    const box = document.getElementById("crosshair-box");
    const container = document.getElementById("container");

    // 默认开启十字光标，支持快捷开关
    window._showCrosshair = true;

    // 监听鼠标在画布移动（直接取客户端屏幕坐标，响应速度最快，0延迟）
    container.addEventListener("mousemove", e => {
        if (!window._showCrosshair) return;

        const rect = container.getBoundingClientRect();
        const clientX = e.clientX - rect.left;
        const clientY = e.clientY - rect.top;

        // 水平线跟随鼠标 Y 坐标
        lineH.setAttribute("y1", clientY);
        lineH.setAttribute("y2", clientY);

        // 垂直线跟随鼠标 X 坐标
        lineV.setAttribute("x1", clientX);
        lineV.setAttribute("x2", clientX);

        // 鼠标靶心小矩形居中对齐 (宽8高8，偏移-4)
        box.setAttribute("x", clientX - 4);
        box.setAttribute("y", clientY - 4);
    });

    // 鼠标移出画布时隐藏十字光标
    container.addEventListener("mouseleave", () => {
        lineH.setAttribute("y1", -100);
        lineH.setAttribute("y2", -100);
        lineV.setAttribute("x1", -100);
        lineV.setAttribute("x2", -100);
        box.setAttribute("x", -100);
        box.setAttribute("y", -100);
    });

    // 鼠标移入画布时恢复
    container.addEventListener("mouseenter", () => {
        if (!window._showCrosshair) return;
    });

    // 切换十字光标开关接口 (供快捷键或 WPF 调用)
    window.toggleCrosshair = function (enabled) {
        window._showCrosshair = typeof enabled === "boolean" ? enabled : !window._showCrosshair;
        crossSvg.style.display = window._showCrosshair ? "block" : "none";
        return window._showCrosshair;
    };

    // ★ Round 12：十字光标颜色随画布主题（setCanvasTheme 调用）
    window.setCrosshairColor = function (color) {
        if (!color) return;
        try {
            lineH.setAttribute("stroke", color);
            lineV.setAttribute("stroke", color);
        } catch (e) { /* 忽略 */ }
    };
})();

