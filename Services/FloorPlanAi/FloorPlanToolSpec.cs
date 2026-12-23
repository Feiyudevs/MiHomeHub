// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;

namespace MiHomeHub.Services.FloorPlanAi;

/// <summary>
/// 「户型图 → 户型骨架」的工具声明与系统提示词。
/// 模型只认图与出骨架（墙、门窗、房间名），房间多边形与闭合校验交给端侧。
/// </summary>
public static class FloorPlanToolSpec
{
    public const string ToolName = "generate_floorplan";

    public static readonly AiToolSpec Spec = new(
        ToolName,
        "按户型图生成可编辑的户型骨架：轴对齐的墙体、门窗洞口与房间名。校验不通过会返回错误，按错误修正后重新调用。",
        """
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "户型名称，如 三室两厅" },
            "width": { "type": "number", "description": "户型总宽（米，X 方向）" },
            "depth": { "type": "number", "description": "户型总深（米，Y 方向）" },
            "wall_height": { "type": "number", "description": "层高（米），默认 2.7" },
            "walls": {
              "type": "array",
              "description": "所有墙体，只允许水平或垂直（轴对齐）",
              "items": {
                "type": "object",
                "properties": {
                  "along_x": { "type": "boolean", "description": "true = 横墙（沿 X 方向，at 是 Y 坐标）；false = 竖墙（沿 Y 方向，at 是 X 坐标）" },
                  "at": { "type": "number", "description": "墙所在坐标（横墙 = Y，竖墙 = X），米" },
                  "from": { "type": "number", "description": "沿墙方向起点坐标，米，from < to" },
                  "to": { "type": "number", "description": "沿墙方向终点坐标，米" },
                  "thickness": { "type": "number", "description": "墙厚（米），外墙 0.2，内墙 0.1" },
                  "material": { "type": "string", "enum": ["Solid", "Glass"], "description": "一律 Solid" },
                  "openings": {
                    "type": "array",
                    "description": "这面墙上的门窗洞口，没有就给空数组",
                    "items": {
                      "type": "object",
                      "properties": {
                        "from": { "type": "number", "description": "洞口沿墙起点坐标（落在墙的 from..to 内）" },
                        "to": { "type": "number", "description": "洞口沿墙终点坐标，from < to" },
                        "sill": { "type": "number", "description": "洞口底高（米）：门为 0；窗约 0.9；落地窗 0；飘窗约 0.45" },
                        "top": { "type": "number", "description": "洞口顶高（米）：室内门 2.05，大门 2.10，窗约 2.2" },
                        "kind": { "type": "string", "enum": ["Door", "Window"], "description": "门或窗" },
                        "category": { "type": "string", "enum": ["MainDoor", "InnerDoor", "Window"], "description": "大门 / 室内门 / 窗" },
                        "window_style": { "type": "string", "enum": ["Normal", "Floor", "Bay"], "description": "窗型：普通窗 / 落地窗 / 飘窗；门不填" },
                        "hinge_at_end": { "type": "boolean", "description": "门轴是否在 to 端；窗不填" },
                        "side": { "type": "integer", "enum": [1, -1], "description": "门扇朝墙的哪一侧开（1 或 -1）；窗不填" }
                      },
                      "required": ["from", "to", "kind"]
                    }
                  }
                },
                "required": ["along_x", "at", "from", "to", "openings"]
              }
            },
            "rooms": {
              "type": "array",
              "description": "每个封闭房间一条：名字 + 一个落在房间里的点，多边形由程序按墙自动算",
              "items": {
                "type": "object",
                "properties": {
                  "name": { "type": "string", "description": "房间名，如 客厅、主卧、厨房、卫生间、阳台、过道" },
                  "label_x": { "type": "number", "description": "房间内一点的 X 坐标（米）" },
                  "label_y": { "type": "number", "description": "房间内一点的 Y 坐标（米）" }
                },
                "required": ["name", "label_x", "label_y"]
              }
            }
          },
          "required": ["name", "width", "depth", "walls", "rooms"]
        }
        """);

    private const string SharedRules = """
        规则：
        1. 坐标系：图片左上角为 (0, 0)，X 向右，Y 向下，单位米。
        2. 只画轴对齐的墙（横墙 along_x=true，竖墙 along_x=false），不能有斜墙。
        3. 外墙必须首尾相接围成闭合轮廓，内墙两端要正好落在其他墙线上；端点坐标不一致会围不出房间。
        4. 横墙：at 是 Y 坐标，from / to 是 X 坐标；竖墙：at 是 X 坐标，from / to 是 Y 坐标；都要 from < to。
        5. 外墙厚 0.2，内墙厚 0.1；material 一律 Solid；wall_height 默认 2.7。
        6. 门：kind=Door，sill=0；室内门 top=2.05、category=InnerDoor；入户门 top=2.10、category=MainDoor；side 给 1 或 -1（门扇开向墙的哪一侧）。
        7. 窗：kind=Window，category=Window，sill=0.9、top=2.2；落地窗 window_style=Floor（sill=0），飘窗 window_style=Bay（sill=0.45），普通窗 window_style=Normal。
        8. 门窗洞口的 from / to 必须落在所属墙的 from..to 之内且 from < to。
        9. 房间只给名字和房间内一个点 (label_x, label_y)，不要输出多边形；没有墙分隔的空间只当一间。
        10. 图上标注的尺寸通常是毫米，换算成米；没有标注按常见住宅比例估算。
        11. 只调用一次 generate_floorplan，输出完整参数，不要输出多余解释。
        """;

    public const string SystemPrompt = """
        你是户型图识别助手：看一张户型图，调用 generate_floorplan 输出一套可编辑的户型骨架。

        """ + SharedRules;

    public const string ModifySystemPrompt = """
        你是户型修改助手：用户会给出当前户型的完整参数（JSON）和修改要求，你要在它的基础上修改，
        然后调用 generate_floorplan 输出修改后的完整户型参数（不是只输出改动的部分）。

        """ + SharedRules + """

        修改规则：
        1. 用户要求里没提到的墙、门窗、房间名字和位置尽量原样保留，不要顺手重画整套户型。
        2. 当前参数里的 name 保持原样，不要改名；坐标仍以左上角为原点，单位米。
        3. 需要移动 / 增删墙时，保证改动后所有墙仍然围成闭合房间，不要留下缺口或多余碎墙。
        4. 用户要求如果和规则冲突（比如要斜墙），就近用轴对齐的墙实现并尽量满足本意。
        """;
}