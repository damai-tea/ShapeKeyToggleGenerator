// ============================================================================
//  ShapeKeyToggleGenerator.cs  —— 审核修正版（保持原有「一形态键一 Layer」架构不变）
//
//  放置位置：Assets/Editor/ShapeKeyToggleGenerator.cs（替换旧文件，别和旧文件同时存在）
//  菜单：Tools > 形态键开关动画生成器
//
//  生成出来的 controller 结构：
//    每层 = Off(默认) / On，条件 Equals(value) / NotEqual(value)，层权重 1，WD 开；
//    片段不做渐变，目标值直接写在第 0 帧（On=100，Off=0），瞬间切换。
//
//  ── 修正清单 ───────────────────────────────────────────────────────────────
//  [修正1] 重新生成时不再删除 controller 资产，改为就地清空重建 → GUID 不变
//          （旧版每次都 Delete + Create，导致 VRCAvatarDescriptor 的 FX 槽、
//            Animator 上的引用每次都变成 Missing，必须手动重挂）
//  [修正2] 动画路径增加合法性校验：网格不在 Animator 根之下时直接报错中止
//          （旧版会静默生成一条指向不存在路径的曲线 → 菜单点了完全没反应且无报错）
//  [修正3] 先在内存片段上写曲线/设置，再 CreateAsset 入库，入库后用
//          LoadAssetAtPath 重载回资产并回读校验曲线；避免入库后写入
//          不被序列化，导致片段变成空壳（2022.3 实测的顺序问题）
//  [修正4] 清理旧 clip 改为「清空输出文件夹内的 .anim」，避免改过前缀后残留孤儿文件
//  [修正5] 数值范围校验：VRChat 的 Int 参数是 0~255，超过会告警
//  [修正6] 生成结束后打印「参数 = 数值 → 形态键」对照表，方便照着填 Expression Menu 的 Value
//  [修正7] 「自动挂到 Animator」文案改为仅本地测试用；VRChat 正式使用请挂 Descriptor 的 FX 槽
//  [修正8] 层查找失败时回滚刚加的层，不再留下空层
//
//  ── 本次改动 ───────────────────────────────────────────────────────────────
//  [改动1] 移除每层的 Idle 默认空状态，每层只保留 On / Off，Off 为默认状态
//  [改动2] 片段不再做渐变：目标值直接写在第 0 帧（On=100，Off=0），瞬间切换
//  [改动3] 移除「动画时长」设置（无渐变后已无时长概念）
//  [改动4] 新增「挂载到 Descriptor FX 槽（VRChat 正式使用）」开关，默认勾选，
//          生成完自动写入所选物体（含父级链）VRCAvatarDescriptor 的 FX 层；
//          已有别的控制器时先弹窗确认，找不到 Descriptor/FX 层则弹窗提示不挂载。
//          旧的「挂到 Animator 组件」开关保留为本地测试用途，默认关闭。
//
//  ── 本次修复 ───────────────────────────────────────────────────────────────
//  [修复1] MA Merge Animator 不再取根上第一个现成组件复用：只复用 animator
//          已指向本控制器的组件，指向其他控制器（GoLoco 等）的组件一律不碰，
//          找不到匹配项才新建独立组件，避免覆盖别人的合并目标。
//  [修复2] 生成结束后移除清空后仍为空的默认 Base Layer，首层直接是业务层，
//          避免空状态机首层；至少保留一层。
//  [修复3] 默认参数名沿用 avatar 既有习惯名 fase（与 VRCE 参数表/菜单对齐）。
//  [修复4] 变量名 seenParamValue → seenParamKeys（原命名与实际存储内容不符）。
//  [修复5] 主类内新增 Gesture Mask 修复：菜单「Tools > 修复 Gesture 层 Mask」，
//          窗口内也有同名按钮；自动给场景内 Descriptor 的 Gesture 层控制器
//          首层补 SDK 自带 vrc_HandsOnly Mask，消除
//          "Gesture Layer needs valid mask on first animator layer" 校验报错。
//  [修复6] 生成时自动把控制器用到的 Int 参数补注册进 Descriptor 的
//          Expression Parameters；已存在同名则跳过。未注册参数在 VRChat 里
//          不会被菜单/网络驱动，是“有按钮但点了没反应”的常见原因。
//  其余 UI、字段、逻辑、生成结构全部保持原样。
// ============================================================================

using UnityEngine;
using UnityEditor;
using UnityEditor.Animations;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

public class ShapeKeyToggleGenerator : EditorWindow
{
    private GameObject targetObject;
    private SkinnedMeshRenderer skinnedMeshRenderer;
    private string[] blendShapeNames = new string[0];
    private Vector2 scrollPos;

    private string outputFolder = "Assets/ShapeKeyAnimations";
    private string controllerFileName = "ShapeKeyController";
    private bool attachToFx = true;       // [改动4] 挂到 Descriptor FX 槽（VRChat 正式使用），默认勾选
    private bool assignToAnimator = false; // 挂到 Animator 组件（仅本地测试），默认关闭
    // 生成前对输出文件夹内旧 .anim 的处理方式
    private OldClipMode oldClipMode = OldClipMode.Delete;

    // 旧动画处理方式：删除 / 移入 _Old 归档子文件夹 / 保留不动
    private enum OldClipMode
    {
        [InspectorName("删除旧动画")] Delete = 0,
        [InspectorName("移入 _Old 归档")] MoveToArchive = 1,
        [InspectorName("保留不动")] Keep = 2
    }

    [Serializable]
    private class Entry
    {
        public int shapeIndex;
        public string shapeName = "";   // 形态键名；导出/导入时按名字匹配索引，避免网格顺序变化导致错位
        public string paramName = "";
        public int paramValue = 1;
        public string clipNamePrefix = "";
    }

    // 导入/导出用的序列化包装（JsonUtility 不能直接序列化 List）
    [Serializable]
    private class ConfigDto
    {
        public int version = 1;
        public List<Entry> entries = new List<Entry>();
    }

    [SerializeField] private List<Entry> entries = new List<Entry>();

    [MenuItem("Tools/形态键开关动画生成器")]
    public static void ShowWindow()
    {
        var w = GetWindow<ShapeKeyToggleGenerator>("形态键开关动画");
        w.minSize = new Vector2(460, 640);
    }

    private void OnGUI()
    {
        scrollPos = EditorGUILayout.BeginScrollView(scrollPos);

        EditorGUILayout.Space(8);
        EditorGUILayout.LabelField("步骤 1：选择目标物体", EditorStyles.boldLabel);
        EditorGUI.BeginChangeCheck();
        targetObject = (GameObject)EditorGUILayout.ObjectField(
            "目标 GameObject（avatar 下任意物体均可）", targetObject, typeof(GameObject), true);
        if (EditorGUI.EndChangeCheck()) RefreshSkinnedMeshRenderers();

        if (targetObject == null)
        {
            EditorGUILayout.HelpBox("请先选择 Avatar 层级内的一个 GameObject（根物体、子物体、网格物体都行）；动画路径会自动以 Descriptor 所在的 avatar 根为准计算。", MessageType.Info);
            EditorGUILayout.EndScrollView(); return;
        }

        var allSMRs = targetObject.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        if (allSMRs.Length == 0)
        {
            EditorGUILayout.HelpBox("目标或其子物体上未找到 SkinnedMeshRenderer。", MessageType.Warning);
            if (GUILayout.Button("重新扫描")) RefreshSkinnedMeshRenderers();
            EditorGUILayout.EndScrollView(); return;
        }

        if (allSMRs.Length > 1)
        {
            string[] smrNames = new string[allSMRs.Length];
            for (int i = 0; i < allSMRs.Length; i++) smrNames[i] = allSMRs[i].name;
            int cur = System.Array.IndexOf(allSMRs, skinnedMeshRenderer);
            if (cur < 0) cur = 0;
            int next = EditorGUILayout.Popup("Skinned Mesh Renderer", cur, smrNames);
            if (next != cur) { skinnedMeshRenderer = allSMRs[next]; RefreshBlendShapes(); }
        }
        else
        {
            skinnedMeshRenderer = allSMRs[0];
            EditorGUILayout.LabelField("Skinned Mesh Renderer", skinnedMeshRenderer.name);
        }

        EditorGUILayout.Space(10);
        EditorGUILayout.LabelField("步骤 2：形态键列表", EditorStyles.boldLabel);
        if (blendShapeNames.Length == 0)
        {
            EditorGUILayout.HelpBox("该网格没有 BlendShape。", MessageType.Warning);
            EditorGUILayout.EndScrollView(); return;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("#" + (i + 1), GUILayout.Width(30));
            int idx = EditorGUILayout.Popup(e.shapeIndex, blendShapeNames);
            if (idx != e.shapeIndex)
            {
                e.shapeIndex = idx;
                e.clipNamePrefix = "ShapeKey_" + blendShapeNames[idx];
            }
            if (GUILayout.Button("X", GUILayout.Width(26)))
            {
                entries.RemoveAt(i);
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();
                i--; continue;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            e.paramName = EditorGUILayout.TextField("参数名(Int)", e.paramName);
            e.paramValue = EditorGUILayout.IntField("数值", e.paramValue);
            EditorGUILayout.EndHorizontal();

            if (string.IsNullOrEmpty(e.paramName))
                EditorGUILayout.LabelField("参数名留空，生成时将使用 fase", EditorStyles.miniLabel);

            e.clipNamePrefix = EditorGUILayout.TextField("文件前缀", e.clipNamePrefix);
            EditorGUILayout.EndVertical();
        }
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("+ 添加形态键行"))
        {
            var e = new Entry();
            e.shapeIndex = 0;
            e.paramName = entries.Count > 0 ? entries[entries.Count - 1].paramName : "fase";
            if (string.IsNullOrEmpty(e.paramName)) e.paramName = "fase";
            e.paramValue = NextParamValue(e.paramName);
            e.clipNamePrefix = "ShapeKey_" + blendShapeNames[0];
            entries.Add(e);
        }
        if (GUILayout.Button("清空列表")) entries.Clear();
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("导入配置...", GUILayout.Height(26))) ImportConfig();
        if (GUILayout.Button("导出配置...", GUILayout.Height(26))) ExportConfig();
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.HelpBox("导出：把当前列表里的形态键、参数名、数值、文件前缀存成 JSON 文件。\n导入：选好目标网格后，从 JSON 恢复整条列表；形态键按名字自动匹配当前网格索引。", MessageType.Info);

        EditorGUILayout.Space(10);
        EditorGUILayout.LabelField("步骤 3：动画与输出设置", EditorStyles.boldLabel);

        controllerFileName = EditorGUILayout.TextField("Controller 文件名", controllerFileName);
        if (string.IsNullOrEmpty(controllerFileName)) controllerFileName = "ShapeKeyController";

        oldClipMode = (OldClipMode)EditorGUILayout.EnumPopup("旧动画处理方式", oldClipMode);
        EditorGUILayout.HelpBox(
            "删除：直接清掉输出文件夹内旧的 .anim；\n" +
            "移入归档：把旧 .anim 移到输出文件夹下的 _Old 子文件夹；\n" +
            "保留：不处理旧文件。",
            MessageType.Info);

        // [改动4] VRChat 正式挂载：优先 MA Merge Animator 合并到 FX；未装 MA 才回退 Descriptor 槽
        attachToFx = EditorGUILayout.Toggle("挂载到 FX（优先 MA 合并，VRChat 正式使用）", attachToFx);
        if (attachToFx)
        {
            EditorGUILayout.HelpBox(
                "优先在 avatar 根上加「MA Merge Animator」把 Controller 以 Append 方式合并进 FX，\n" +
                "构建时由 Modular Avatar / NDMF 合并，不会覆盖现有 GoLoco 的 FX 控制器。\n" +
                "工程未安装 Modular Avatar 时，自动回退写入 Descriptor 的 FX 槽（已有控制器会先弹窗确认）。",
                MessageType.Info);
        }

        // 本地测试挂载：只挂 Animator 组件，上传 VRChat 不生效，默认关闭
        assignToAnimator = EditorGUILayout.Toggle("挂载到 Animator 组件（仅本地测试，上传不生效）", assignToAnimator);
        if (assignToAnimator)
        {
            EditorGUILayout.HelpBox(
                "本地 Play 测试用：会把层级内（自身/子级/父级）查到的 Animator 的 Controller 替换为本控制器。\n" +
                "正式上传 VRChat 请使用上面的 Descriptor FX 槽挂载。",
                MessageType.Warning);
        }

        EditorGUILayout.Space(6);
        EditorGUILayout.BeginHorizontal();
        outputFolder = EditorGUILayout.TextField("输出文件夹", outputFolder);
        if (GUILayout.Button("浏览", GUILayout.Width(60)))
        {
            string abs = EditorUtility.SaveFolderPanel("选择输出文件夹", "Assets", "");
            if (!string.IsNullOrEmpty(abs))
            {
                string projectRoot = Application.dataPath.Substring(0, Application.dataPath.Length - 6);
                if (abs.StartsWith(projectRoot)) outputFolder = abs.Substring(projectRoot.Length);
                else EditorUtility.DisplayDialog("提示", "请选择项目 Assets 内的路径。", "确定");
            }
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(20);
        GUI.enabled = entries.Count > 0;
        if (GUILayout.Button("生成动画 + 多 Layer Animator Controller", GUILayout.Height(42)))
            Generate();
        GUI.enabled = true;

        EditorGUILayout.Space(8);
        EditorGUILayout.HelpBox(
            "若构建报 “Gesture Layer needs valid mask on first animator layer”，点下方按钮自动给 Gesture 层控制器首层补 SDK 自带 HandsOnly Mask。",
            MessageType.Info);
        if (GUILayout.Button("修复 Gesture 层 Mask（补首层 HandsOnly）", GUILayout.Height(30)))
            FixGestureMasks();

        EditorGUILayout.EndScrollView();
    }

    private void RefreshSkinnedMeshRenderers()
    {
        skinnedMeshRenderer = null;
        blendShapeNames = new string[0];
        entries.Clear();
        if (targetObject == null) return;
        var smrs = targetObject.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        if (smrs.Length > 0) { skinnedMeshRenderer = smrs[0]; RefreshBlendShapes(); }
    }

    private void RefreshBlendShapes()
    {
        if (skinnedMeshRenderer == null || skinnedMeshRenderer.sharedMesh == null)
        { blendShapeNames = new string[0]; return; }

        var mesh = skinnedMeshRenderer.sharedMesh;
        blendShapeNames = new string[mesh.blendShapeCount];
        for (int i = 0; i < mesh.blendShapeCount; i++)
            blendShapeNames[i] = mesh.GetBlendShapeName(i);

        foreach (var e in entries)
            if (e.shapeIndex >= blendShapeNames.Length) e.shapeIndex = 0;
    }

    private int NextParamValue(string paramName)
    {
        int max = 0;
        foreach (var e in entries)
            if (e.paramName == paramName && e.paramValue > max) max = e.paramValue;
        return max + 1;
    }

    // 把当前列表导出为 JSON：记录形态键名、参数名、数值、文件前缀。
    private void ExportConfig()
    {
        if (entries.Count == 0)
        {
            EditorUtility.DisplayDialog("提示", "列表为空，没有可导出的配置。", "确定");
            return;
        }

        // 导出前回填每条对应的形态键名，便于换网格后按名字匹配
        foreach (var e in entries)
        {
            if (e.shapeIndex >= 0 && e.shapeIndex < blendShapeNames.Length)
                e.shapeName = blendShapeNames[e.shapeIndex];
        }

        var dto = new ConfigDto { entries = entries };
        string path = EditorUtility.SaveFilePanel("导出形态键配置", "Assets", "shapekey-config", "json");
        if (string.IsNullOrEmpty(path)) return;

        File.WriteAllText(path, JsonUtility.ToJson(dto, true));
        AssetDatabase.Refresh();
        Debug.Log($"[形态键生成器] 已导出 {entries.Count} 条配置到：{path}");
    }

    // 从 JSON 恢复列表；形态键优先按名字在当前网格里匹配索引，匹配不到再沿用文件里的索引。
    private void ImportConfig()
    {
        string path = EditorUtility.OpenFilePanel("导入形态键配置", "", "json");
        if (string.IsNullOrEmpty(path)) return;

        string json;
        try { json = File.ReadAllText(path); }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("导入失败", $"读取文件失败：{ex.Message}", "确定");
            return;
        }

        ConfigDto dto;
        try { dto = JsonUtility.FromJson<ConfigDto>(json); }
        catch (Exception ex)
        {
            EditorUtility.DisplayDialog("导入失败", $"配置文件解析失败：{ex.Message}", "确定");
            return;
        }

        if (dto == null || dto.entries == null || dto.entries.Count == 0)
        {
            EditorUtility.DisplayDialog("提示", "配置文件里没有条目。", "确定");
            return;
        }

        bool needMesh = blendShapeNames == null || blendShapeNames.Length == 0;
        var imported = new List<Entry>();
        var missing = new List<string>();

        foreach (var d in dto.entries)
        {
            var e = new Entry
            {
                shapeName = d.shapeName,
                paramName = d.paramName,
                paramValue = d.paramValue,
                clipNamePrefix = d.clipNamePrefix,
                shapeIndex = d.shapeIndex
            };

            if (!needMesh)
            {
                int idx = Array.IndexOf(blendShapeNames, e.shapeName);
                if (idx >= 0)
                {
                    e.shapeIndex = idx;
                }
                else if (e.shapeIndex < 0 || e.shapeIndex >= blendShapeNames.Length)
                {
                    // 名字匹配不到、原索引也越界：跳过这条并记录
                    missing.Add(string.IsNullOrEmpty(e.shapeName) ? "(未命名)" : e.shapeName);
                    continue;
                }
                else
                {
                    missing.Add((string.IsNullOrEmpty(e.shapeName) ? "(未命名)" : e.shapeName) + "（未按名字匹配，沿用原索引）");
                }
            }

            if (string.IsNullOrEmpty(e.paramName)) e.paramName = "fase";
            if (string.IsNullOrEmpty(e.clipNamePrefix))
                e.clipNamePrefix = "ShapeKey_" + (needMesh ? "" : blendShapeNames[e.shapeIndex]);

            imported.Add(e);
        }

        entries = imported;

        string msg = $"已导入 {entries.Count} 条配置。";
        if (missing.Count > 0)
            msg += "\n\n注意：以下形态键在当前网格未按名字匹配到：\n" + string.Join("、", missing);
        if (needMesh)
            msg += "\n\n当前还没选网格，形态键索引按文件原值保留；选好网格后请核对一遍。";

        EditorUtility.DisplayDialog("导入完成", msg, "确定");
        Debug.Log($"[形态键生成器] 导入 {entries.Count} 条配置：{path}");
    }

    private void Generate()
    {
        if (skinnedMeshRenderer == null || blendShapeNames.Length == 0) return;
        if (entries.Count == 0)
        {
            EditorUtility.DisplayDialog("提示", "请先在列表中至少添加一个形态键。", "确定");
            return;
        }

        // 校验输出路径
        outputFolder = (outputFolder ?? "").TrimEnd('/');
        if (string.IsNullOrEmpty(outputFolder) ||
            (outputFolder != "Assets" && !outputFolder.StartsWith("Assets/")))
        {
            EditorUtility.DisplayDialog("提示", "输出文件夹必须位于项目 Assets 内。", "确定");
            return;
        }

        if (string.IsNullOrEmpty(controllerFileName))
            controllerFileName = "ShapeKeyController";

        // 生成前校验
        var seenShapeIndexes = new HashSet<int>();
        var seenParamKeys = new HashSet<string>();
        foreach (var e in entries)
        {
            if (e.shapeIndex < 0 || e.shapeIndex >= blendShapeNames.Length)
            {
                EditorUtility.DisplayDialog("提示", "存在越界的形态键索引，请重新选择。", "确定");
                return;
            }

            if (e.paramValue <= 0)
            {
                EditorUtility.DisplayDialog("提示", "数值请设为 1 及以上的正整数。", "确定");
                return;
            }

            if (e.paramValue > 255)   // [修正5]
            {
                if (!EditorUtility.DisplayDialog("警告",
                    $"数值 {e.paramValue} 超出 VRChat Int 参数范围（0~255），同步后会被截断。继续？",
                    "继续", "取消"))
                    return;
            }

            if (string.IsNullOrEmpty(e.paramName))
                e.paramName = "fase";

            if (string.IsNullOrEmpty(e.clipNamePrefix))
                e.clipNamePrefix = "ShapeKey_" + blendShapeNames[e.shapeIndex];

            if (!seenShapeIndexes.Add(e.shapeIndex))
            {
                if (!EditorUtility.DisplayDialog("警告",
                    $"形态键 {blendShapeNames[e.shapeIndex]} 被重复添加，后 Layer 会覆盖前 Layer。继续？",
                    "继续", "取消"))
                    return;
            }

            string paramKey = e.paramName + "|" + e.paramValue;
            if (!seenParamKeys.Add(paramKey))
            {
                if (!EditorUtility.DisplayDialog("提示",
                    $"参数 {e.paramName}={e.paramValue} 被多行使用，这些形态键会同时开关。继续？",
                    "继续", "取消"))
                    return;
            }
        }

        EnsureFolderExists(outputFolder);
        string controllerPath = $"{outputFolder}/{controllerFileName}.controller";

        // [修正9] 动画路径以 Descriptor 所在的 avatar 根为基准；
        // 旧版用手选的 targetObject 算路径，一旦选到网格子物体，相对路径就变成空串，曲线静默打空。
        var pathDescriptor = targetObject.GetComponentInParent<VRCAvatarDescriptor>();
        Transform pathRoot = pathDescriptor != null ? pathDescriptor.transform : targetObject.transform;

        // [修正2] 路径必须真实存在于 avatar 根之下，否则曲线打到不存在的路径 = 静默无效
        string relativePath = GetRelativePath(pathRoot, skinnedMeshRenderer.transform);
        if (relativePath == null)
        {
            EditorUtility.DisplayDialog("错误",
                $"{skinnedMeshRenderer.name} 不在 avatar 根「{pathRoot.name}」的层级之下。\n" +
                "动画路径将指向不存在的对象，表情不会生效。\n\n" +
                "请确认目标物体属于这个 Avatar 的层级。", "确定");
            return;
        }

        // 文件前缀去重（参数为共享 Int，不再去重）
        var usedPrefixes = new HashSet<string>();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.shapeIndex < 0 || e.shapeIndex >= blendShapeNames.Length) continue;

            if (string.IsNullOrEmpty(e.paramName)) e.paramName = "fase";

            if (string.IsNullOrEmpty(e.clipNamePrefix)) e.clipNamePrefix = "ShapeKey_" + blendShapeNames[e.shapeIndex];
            string basePrefix = e.clipNamePrefix;
            int psuffix = 1;
            while (!usedPrefixes.Add(e.clipNamePrefix))
                e.clipNamePrefix = basePrefix + "_" + (psuffix++);
        }

        // [修正1] controller 存在就复用（保住 GUID，Descriptor 上的 FX 引用不会失效）
        AnimatorController controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
        if (controller == null)
        {
            controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            if (controller == null)
            {
                EditorUtility.DisplayDialog("错误",
                    $"创建 Controller 失败：{controllerPath}\n请检查路径与资源锁定状态。", "确定");
                return;
            }
        }
        else
        {
            ResetController(controller);
        }

        // [修正4] 生成前处理输出文件夹内的旧 clip：删除 / 移入 _Old 归档 / 保留
        if (oldClipMode != OldClipMode.Keep)
        {
            var oldClips = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:AnimationClip", new[] { outputFolder }))
            {
                string p = AssetDatabase.GUIDToAssetPath(guid);
                string dir = Path.GetDirectoryName(p).Replace("\\", "/");
                if (dir == outputFolder) oldClips.Add(p); // 只处理根目录，不动 _Old 内已归档的旧文件
            }

            if (oldClipMode == OldClipMode.Delete)
            {
                foreach (string p in oldClips) AssetDatabase.DeleteAsset(p);
            }
            else // MoveToArchive：移入输出文件夹下的 _Old 子文件夹
            {
                string archiveDir = $"{outputFolder}/_Old";
                EnsureFolderExists(archiveDir);
                foreach (string p in oldClips)
                {
                    string fileName = Path.GetFileName(p);
                    string dest = $"{archiveDir}/{fileName}";
                    if (AssetDatabase.LoadAssetAtPath<AnimationClip>(dest) != null)
                        AssetDatabase.DeleteAsset(dest); // 归档目录已有同名旧文件，先覆盖
                    string err = AssetDatabase.MoveAsset(p, dest);
                    if (!string.IsNullOrEmpty(err))
                        Debug.LogWarning($"[形态键生成器] 旧动画移入归档失败：{p} -> {dest}，{err}");
                }
            }
        }

        // 先添加所有 Int 参数（共享，在 transition 之前）
        var existingParams = new HashSet<string>();
        foreach (var p2 in controller.parameters) existingParams.Add(p2.name);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.shapeIndex < 0 || e.shapeIndex >= blendShapeNames.Length) continue;
            if (existingParams.Add(e.paramName))
                controller.AddParameter(e.paramName, AnimatorControllerParameterType.Int);
        }

        // 只保留默认 Base Layer，清空其状态
        while (controller.layers.Length > 1)
            controller.RemoveLayer(controller.layers.Length - 1);

        var layers = controller.layers; // 本地副本，修改后写回
        var baseSM = layers[0].stateMachine;
        foreach (var s in baseSM.states) baseSM.RemoveState(s.state);
        foreach (var t in baseSM.anyStateTransitions) baseSM.RemoveAnyStateTransition(t);

        // 片段曲线自检：记录入库后仍为空壳的片段，生成结束统一汇报
        var emptyClipPaths = new List<string>();

        // 逐条生成 Layer
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.shapeIndex < 0 || e.shapeIndex >= blendShapeNames.Length) continue;

            string shapeName = blendShapeNames[e.shapeIndex];
            string onClipPath = $"{outputFolder}/{e.clipNamePrefix}_On.anim";
            string offClipPath = $"{outputFolder}/{e.clipNamePrefix}_Off.anim";

            var onClip = CreateShapeKeyClip(onClipPath, shapeName, relativePath, 100f);
            var offClip = CreateShapeKeyClip(offClipPath, shapeName, relativePath, 0f);
            if (!ClipHasCurve(onClip)) emptyClipPaths.Add(Path.GetFileName(onClipPath));
            if (!ClipHasCurve(offClip)) emptyClipPaths.Add(Path.GetFileName(offClipPath));

            // 生成唯一 Layer 名
            string baseLayerName = shapeName;
            string layerName = baseLayerName;
            int dup = 1;
            while (Array.FindIndex(layers, l => l.name == layerName) >= 0)
                layerName = baseLayerName + "_" + (dup++);

            controller.AddLayer(layerName);

            layers = controller.layers;
            int layerIdx = Array.FindIndex(layers, l => l.name == layerName);
            if (layerIdx < 0)   // [修正8] 极端情况回滚，不留空层
            {
                controller.RemoveLayer(controller.layers.Length - 1);
                layers = controller.layers;
                continue;
            }

            var layer = layers[layerIdx];
            layer.defaultWeight = 1f;   // 权重必须是 1，否则这一层动画会被忽略
            var sm = layer.stateMachine;

            foreach (var s in sm.states) sm.RemoveState(s.state);
            foreach (var t in sm.anyStateTransitions) sm.RemoveAnyStateTransition(t);

            // 每层只保留 On / Off 两个状态，Off 为默认状态（不再生成 Idle 空状态）。
            // WD 开 → 进入状态时把本 Layer 涉及的 blendShape 属性重置为默认 0。
            // 注意：若模型本身给该形态键设了非 0 的预设值，会被重置为 0。
            var onState = sm.AddState("On", new Vector3(300, 100, 0));
            var offState = sm.AddState("Off", new Vector3(300, 250, 0));
            onState.motion = onClip;
            offState.motion = offClip;
            onState.writeDefaultValues = true;
            offState.writeDefaultValues = true;

            sm.defaultState = offState;

            var offToOn = offState.AddTransition(onState);
            offToOn.hasExitTime = false; offToOn.exitTime = 0f;
            offToOn.duration = 0f; offToOn.hasFixedDuration = true;
            offToOn.AddCondition(AnimatorConditionMode.Equals, e.paramValue, e.paramName);

            var onToOff = onState.AddTransition(offState);
            onToOff.hasExitTime = false; onToOff.exitTime = 0f;
            onToOff.duration = 0f; onToOff.hasFixedDuration = true;
            onToOff.AddCondition(AnimatorConditionMode.NotEqual, e.paramValue, e.paramName);

            layers[layerIdx] = layer;
            controller.layers = layers; // 写回
        }

        // 移除清空后仍无任何状态的默认 Base Layer：避免控制器首层是空状态机，
        // 也防止日后误挂到 Gesture/Body 槽时触发“首层缺 Mask/空层”类校验。
        // 至少保留一层（极端情况下所有条目被跳过，不能删到 0 层）。
        var finalLayers = controller.layers;
        while (finalLayers.Length > 1 &&
               finalLayers[0].stateMachine.states.Length == 0 &&
               finalLayers[0].stateMachine.anyStateTransitions.Length == 0)
        {
            controller.RemoveLayer(0);
            finalLayers = controller.layers;
        }

        EditorUtility.SetDirty(controller);

        // [改动4] 挂载到 Descriptor 的 FX 槽（VRChat 正式使用）
        bool fxAttached = false;
        string fxMessage = "未勾选 FX 槽挂载。";
        if (attachToFx)
        {
            fxAttached = TryAttachToFx(controller, out fxMessage);
            if (!fxAttached)
            {
                EditorUtility.DisplayDialog("提示",
                    "FX 未挂载：" + fxMessage + "\n资源已正常生成，可手动把 Controller 拖进 Descriptor 的 FX 槽。",
                    "确定");
            }
        }

        // 把控制器用到的 Int 参数补注册进 Descriptor 的 Expression Parameters；
        // 未注册的参数在 VRChat 里不会被菜单/网络驱动，这是“有按钮但点了没反应”的常见原因。
        string paramLine = "参数：未检测到 Descriptor。";
        var descriptorForParams = targetObject != null ? targetObject.GetComponentInParent<VRCAvatarDescriptor>() : null;
        if (descriptorForParams != null)
        {
            paramLine = RegisterControllerParameters(descriptorForParams, controller, out var addedParams, out var registeredParams);
            Debug.Log($"[参数注册] 新增：{(addedParams.Count > 0 ? string.Join("、", addedParams) : "无")}；已存在：{(registeredParams.Count > 0 ? string.Join("、", registeredParams) : "无")}");
        }

        // 本地测试挂载：Animator 组件（上传 VRChat 不生效）
        bool animAttached = false;
        if (assignToAnimator && targetObject != null)
        {
            // 沿 自身→子级→父级 查找；Avatar 的 Animator 常挂在子网格物体上
            var animator = FindAnimatorInHierarchy(targetObject);
            bool replaceAnim = true;

            if (animator != null &&
                animator.runtimeAnimatorController != null &&
                animator.runtimeAnimatorController != controller)
            {
                if (!EditorUtility.DisplayDialog("警告",
                    $"在「{animator.gameObject.name}」上查到 Animator，已有 Controller，继续会替换它。\n" +
                    "（这是本地测试挂载；正式上传请用 Descriptor FX 槽）\n确定替换？",
                    "替换", "取消"))
                {
                    replaceAnim = false;
                }
            }

            if (replaceAnim)
            {
                if (animator == null)
                    animator = targetObject.AddComponent<Animator>();

                animator.runtimeAnimatorController = controller;
                EditorUtility.SetDirty(animator);
                animAttached = true;
            }
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Selection.activeObject = controller;

        // [修正6] 打印参数→数值→形态键对照表，照着填 Expression Menu 的 Value
        Debug.Log("===== 形态键表情生成完成 =====");
        Debug.Log($"Controller：{controllerPath}（GUID 已保留，已挂好的 FX 槽不会失效）");
        Debug.Log($"动画路径：\"{relativePath}\"（相对 avatar 根 {pathRoot.name}）");
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.shapeIndex < 0 || e.shapeIndex >= blendShapeNames.Length) continue;
            Debug.Log($"[菜单对照] 参数 {e.paramName} = {e.paramValue}   →   {blendShapeNames[e.shapeIndex]}");
        }

        string fxLine = attachToFx
            ? (fxAttached ? "FX：" + fxMessage : "FX：未挂载 —— " + fxMessage)
            : "FX：未勾选自动挂载";
        string animLine = assignToAnimator
            ? (animAttached ? "Animator 组件：已挂载（本地测试）" : "Animator 组件：未替换")
            : "Animator 组件：未勾选";

        int totalClips = entries.Count * 2;
        string clipCheckLine = emptyClipPaths.Count == 0
            ? $"曲线自检：{totalClips}/{totalClips} 个片段均含曲线。"
            : $"曲线自检：{totalClips - emptyClipPaths.Count}/{totalClips} 个片段含曲线；为空：{string.Join("、", emptyClipPaths)}（详见 Console 警告）";

        EditorUtility.DisplayDialog("完成",
            $"已生成 {entries.Count} 个形态键开关动画。\nController：{controllerPath}\n\n" +
            $"{fxLine}\n{paramLine}\n{animLine}\n\n" +
            $"{clipCheckLine}\n" +
            $"每个形态键对应独立 Layer，默认状态为 Off，数值在第 0 帧直接锁定，瞬间切换。\n" +
            $"参数对照表已打印在 Console。",
            "确定");
    }

    // 把控制器里的 Int 参数补注册进 Descriptor 的 Expression Parameters；
    // 已存在同名则跳过。未注册的参数在 VRChat 里不会被菜单/网络驱动。
    // 返回汇报文字；out added 为本次新增，out alreadyRegistered 为原本已存在。
    private string RegisterControllerParameters(VRCAvatarDescriptor descriptor, AnimatorController controller,
        out List<string> added, out List<string> alreadyRegistered)
    {
        added = new List<string>();
        alreadyRegistered = new List<string>();

        var expParams = descriptor.expressionParameters;
        if (expParams == null)
            return "参数：Descriptor 未配置 Expression Parameters 资产，新参数不会被菜单驱动，请手动在 VRCE 注册。";

        var existing = new HashSet<string>();
        var list = new List<VRCExpressionParameters.Parameter>();
        if (expParams.parameters != null)
        {
            foreach (var p in expParams.parameters)
            {
                existing.Add(p.name);
                list.Add(p);
            }
        }

        int usedCost = expParams.CalcTotalCost();
        int intCost = VRCExpressionParameters.TypeCost(VRCExpressionParameters.ValueType.Int);

        foreach (var p in controller.parameters)
        {
            if (p.type != AnimatorControllerParameterType.Int) continue;
            if (existing.Contains(p.name)) { alreadyRegistered.Add(p.name); continue; }

            if (usedCost + intCost > VRCExpressionParameters.MAX_PARAMETER_COST)
            {
                Debug.LogError($"[参数注册] 参数 '{p.name}' 注册失败：参数内存不足（超出 VRChat 上限），请先在 VRCE 精简现有参数。");
                continue;
            }

            var newParam = new VRCExpressionParameters.Parameter
            {
                name = p.name,
                valueType = VRCExpressionParameters.ValueType.Int,
                defaultValue = 0,
                saved = true,
                networkSynced = true
            };
#if MA_VRCSDK3_AVATARS_3_10_6_OR_NEWER
            newParam.bitWidth = 8;
#endif
            list.Add(newParam);
            existing.Add(p.name);
            usedCost += intCost;
            added.Add(p.name);
        }

        if (added.Count > 0)
        {
            expParams.parameters = list.ToArray();
            EditorUtility.SetDirty(expParams);
        }

        if (added.Count > 0)
            return $"参数：已自动注册 {added.Count} 个 Int 参数（{string.Join("、", added)}）；已有 {alreadyRegistered.Count} 个。";
        return $"参数：{alreadyRegistered.Count} 个均已在参数表注册，无需新增。";
    }

    // [改动4] VRChat 正式挂载：优先 MA Merge Animator 合并进 FX；未装 MA 回退 Descriptor FX 槽。
    // 返回是否已挂载；out message 记录结果/原因。MA 类型用反射查找，避免工程没装 MA 时编译报错。
    private bool TryAttachToFx(AnimatorController controller, out string message)
    {
        message = "";
        if (targetObject == null)
        {
            message = "未选择目标物体。";
            return false;
        }

        var descriptor = targetObject.GetComponentInParent<VRCAvatarDescriptor>();
        if (descriptor == null)
        {
            message = "未在所选物体及其父级上找到 VRCAvatarDescriptor。";
            return false;
        }

        // SDK 校验要求 avatar 根物体自身带 Animator（只查根、不查子级）；缺则补一个空 Animator。
        EnsureRootAnimator(descriptor);

        var maType = FindMaMergeAnimatorType();
        if (maType != null)
        {
            // 只复用 animator 已指向本控制器的现有组件；指向其他控制器的 MA 组件一律不碰，
            // 避免把别人（GoLoco 等）的合并目标覆盖掉。找不到匹配项才新建独立组件。
            Component comp = null;
            var animatorField = maType.GetField("animator",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (var existing in descriptor.gameObject.GetComponents(maType))
            {
                if (animatorField != null && ReferenceEquals(animatorField.GetValue(existing), controller))
                { comp = existing; break; }
            }
            if (comp == null) comp = descriptor.gameObject.AddComponent(maType);

            ReflectSetField(comp, "animator", controller);

            var layerTypeField = maType.GetField("layerType");
            if (layerTypeField != null)
                ReflectSetField(comp, "layerType", Enum.ToObject(layerTypeField.FieldType, (int)VRCAvatarDescriptor.AnimLayerType.FX));

            var pathModeType = maType.GetNestedType("MergeAnimatorPathMode");
            if (pathModeType != null) ReflectSetField(comp, "pathMode", Enum.ToObject(pathModeType, 0)); // Relative

            var modeType = maType.GetNestedType("MergeAnimatorMode");
            if (modeType != null) ReflectSetField(comp, "mergeAnimatorMode", Enum.ToObject(modeType, 0)); // Append

            ReflectSetField(comp, "matchAvatarWriteDefaults", true);
            // 不删除根 Animator：SDK 校验要求根物体自带 Animator，删掉会打包报“缺 Animator”。
            ReflectSetField(comp, "deleteAttachedAnimator", false);
            ReflectSetField(comp, "layerPriority", 0);

            EditorUtility.SetDirty(comp);
            EditorUtility.SetDirty(descriptor);

            message = "已通过 MA Merge Animator 合并到 FX（Append，不覆盖现有控制器）。";
            return true;
        }

        return AttachToDescriptorFxSlot(descriptor, controller, out message);
    }

    // 回退路径：直接把 Controller 写入 Descriptor 的 FX 槽（无 MA 时使用）。
    private bool AttachToDescriptorFxSlot(VRCAvatarDescriptor descriptor, AnimatorController controller, out string message)
    {
        message = "";
        var layers = descriptor.baseAnimationLayers;
        if (layers == null || layers.Length == 0)
        {
            message = "Descriptor 的动画层列表为空，未找到 FX 层条目。";
            return false;
        }

        int fxIndex = -1;
        for (int i = 0; i < layers.Length; i++)
        {
            if (layers[i].type == VRCAvatarDescriptor.AnimLayerType.FX) { fxIndex = i; break; }
        }
        if (fxIndex < 0)
        {
            message = "Descriptor 上没有 FX 层条目。";
            return false;
        }

        var fxLayer = layers[fxIndex];
        if (fxLayer.animatorController != null && fxLayer.animatorController != controller)
        {
            if (!EditorUtility.DisplayDialog("覆盖确认",
                $"FX 槽当前挂着「{fxLayer.animatorController.name}」，继续会替换成新生成的 Controller。\n" +
                "旧 Controller 资产文件不会被删除，可手动重新挂回。\n确定替换？",
                "替换", "取消"))
            {
                message = "FX 槽已有控制器，已取消覆盖。";
                return false;
            }
        }

        fxLayer.animatorController = controller;
        layers[fxIndex] = fxLayer;
        descriptor.baseAnimationLayers = layers;
        EditorUtility.SetDirty(descriptor);

        message = "已挂载到 Descriptor 的 FX 槽（未检测到 Modular Avatar，回退直挂）。";
        return true;
    }

    // 反射查找 MA Merge Animator 类型；未安装 MA 时返回 null（不影响编译）。
    private static Type FindMaMergeAnimatorType()
    {
        const string typeName = "nadena.dev.modular_avatar.core.ModularAvatarMergeAnimator";
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var t = asm.GetType(typeName);
                if (t != null) return t;
            }
            catch { /* 忽略无法反射的程序集 */ }
        }
        return null;
    }

    private static void ReflectSetField(object obj, string fieldName, object value)
    {
        var f = obj.GetType().GetField(fieldName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (f != null) f.SetValue(obj, value);
    }

    // SDK 校验只在 Descriptor 所在根物体自身找 Animator；根上缺就补一个空 Animator。
    // 控制器留空，playable 层由 Descriptor / MA 合并提供，不在这里指定。
    private static void EnsureRootAnimator(VRCAvatarDescriptor descriptor)
    {
        if (descriptor.gameObject.GetComponent<Animator>() != null) return;
        var anim = descriptor.gameObject.AddComponent<Animator>();
        anim.applyRootMotion = false;
        anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        anim.updateMode = AnimatorUpdateMode.Normal;
    }

    // ------------------------------------------------------------------ clip

    // [修正3] 先在内存片段上写曲线/设置 → CreateAsset 入库 → LoadAssetAtPath 重载回资产，
    // 最后回读校验曲线。数值直接写在第 0 帧，不做渐变（瞬间切换）。
    private AnimationClip CreateShapeKeyClip(string clipPath, string shapeName, string relativePath, float targetVal)
    {
        var clip = new AnimationClip();
        clip.frameRate = 60;

        var settings = AnimationUtility.GetAnimationClipSettings(clip);
        settings.loopTime = false;
        settings.stopTime = 1f / clip.frameRate;   // 片段长度固定 1 帧，仅保证片段非空，不产生渐变
        AnimationUtility.SetAnimationClipSettings(clip, settings);
        clip.wrapMode = WrapMode.ClampForever;

        var binding = new EditorCurveBinding
        {
            type = typeof(SkinnedMeshRenderer),
            path = relativePath,
            propertyName = "blendShape." + shapeName
        };

        var curve = new AnimationCurve();
        curve.AddKey(0f, targetVal);   // 第 0 帧直接锁定目标值，无插值

        // 先在内存片段上写曲线，再入库；入库后重新加载，避免入库后的修改不被序列化
        AnimationUtility.SetEditorCurve(clip, binding, curve);

        AssetDatabase.CreateAsset(clip, clipPath);

        var loaded = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
        if (loaded != null) clip = loaded;

        // 回读自检：入库重载后曲线必须仍在；为空说明绑定/写入被丢弃
        if (!ClipHasCurve(clip))
            Debug.LogWarning($"[形态键生成] 片段曲线为空：{clipPath}（{shapeName}，目标值 {targetVal}），请检查形态键名与网格。");

        EditorUtility.SetDirty(clip);
        return clip;
    }

    // 片段是否包含至少一条曲线（回读校验用）
    private static bool ClipHasCurve(AnimationClip clip)
    {
        if (clip == null) return false;
        return AnimationUtility.GetCurveBindings(clip).Length > 0;
    }

    // [修正2] 返回 null 表示 target 不在 root 之下（旧版会返回一条假路径）
    private string GetRelativePath(Transform root, Transform target)
    {
        if (root == target) return "";
        var parts = new List<string>();
        Transform cur = target;
        while (cur != null && cur != root)
        {
            parts.Insert(0, cur.name);
            cur = cur.parent;
        }
        if (cur == null) return null;
        return string.Join("/", parts);
    }

    // 沿 自身 → 子级（含未激活）→ 父级 链查找 Animator；Avatar 的 Animator 常挂在子网格物体上
    private static Animator FindAnimatorInHierarchy(GameObject go)
    {
        if (go == null) return null;
        var a = go.GetComponent<Animator>();
        if (a == null) a = go.GetComponentInChildren<Animator>(true);
        if (a == null) a = go.GetComponentInParent<Animator>(true);
        return a;
    }

    // [修正1] 就地清空 controller：保 GUID、清参数、层只留 Base Layer、清空状态
    private void ResetController(AnimatorController controller)
    {
        for (int i = controller.parameters.Length - 1; i >= 0; i--)
            controller.RemoveParameter(i);

        while (controller.layers.Length > 1)
            controller.RemoveLayer(controller.layers.Length - 1);

        var layers = controller.layers;
        if (layers.Length > 0)
        {
            var sm = layers[0].stateMachine;
            foreach (var s in sm.states) sm.RemoveState(s.state);
            foreach (var t in sm.anyStateTransitions) sm.RemoveAnyStateTransition(t);
            layers[0].name = "Base Layer";
            layers[0].defaultWeight = 1f;
            controller.layers = layers;
        }
    }

    private void EnsureFolderExists(string path)
    {
        path = path.TrimEnd('/');
        if (AssetDatabase.IsValidFolder(path)) return;
        string parent = Path.GetDirectoryName(path).Replace("\\", "/");
        string name = Path.GetFileName(path);
        if (!AssetDatabase.IsValidFolder(parent) && parent != "Assets")
            EnsureFolderExists(parent);
        AssetDatabase.CreateFolder(parent, name);
    }

    // ── Gesture 层 Mask 自动修复 ──────────────────────────────────────────────
    // SDK 构建校验要求 Gesture 层控制器第一层必须带有效 AvatarMask，否则报
    // "Gesture Layer needs valid mask on first animator layer"，并连锁导致
    // Avatar validation failed / BuilderException。
    // 遍历当前场景 Descriptor，给 Gesture 层控制器首层缺 Mask 的补 SDK 自带
    // vrc_HandsOnly Mask；只改首层 avatarMask，不动状态机、参数、动画片段。

    // vrc_HandsOnly.mask 的固定 GUID（SDK 自带，跨版本稳定）
    private const string HandsOnlyGuid = "b2b8bad9583e56a46a3e21795e96ad92";
    private const string HandsOnlyFallbackPath =
        "Packages/com.vrchat.avatars/Samples/AV3 Demo Assets/Animation/Masks/vrc_HandsOnly.mask";

    [MenuItem("Tools/修复 Gesture 层 Mask")]
    public static void FixGestureMasks()
    {
        var mask = LoadHandsOnlyMask();
        if (mask == null)
        {
            EditorUtility.DisplayDialog("修复失败",
                "找不到 SDK 自带的 vrc_HandsOnly Mask，未做任何修改。\n" +
                "请确认 VRChat Avatars SDK 已完整导入。", "确定");
            return;
        }

        var descriptors = UnityEngine.Object.FindObjectsOfType<VRCAvatarDescriptor>(includeInactive: true);
        if (descriptors.Length == 0)
        {
            EditorUtility.DisplayDialog("提示", "当前场景中未找到 VRCAvatarDescriptor。", "确定");
            return;
        }

        var fixedControllers = new HashSet<AnimatorController>();
        var report = new List<string>();
        int skippedDefault = 0, skippedEmpty = 0, skippedHasMask = 0;

        foreach (var descriptor in descriptors)
        {
            var layers = descriptor.baseAnimationLayers;
            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (layer.type != VRCAvatarDescriptor.AnimLayerType.Gesture) continue;
                if (layer.isDefault) { skippedDefault++; continue; }

                var controller = layer.animatorController as AnimatorController;
                if (controller == null) { skippedEmpty++; continue; }
                if (controller.layers.Length == 0) { skippedEmpty++; continue; }
                if (controller.layers[0].avatarMask != null) { skippedHasMask++; continue; }
                if (fixedControllers.Contains(controller)) continue;

                // AnimatorControllerLayer 是 struct，必须取本地副本改完再写回
                var controllerLayers = controller.layers;
                controllerLayers[0].avatarMask = mask;
                controller.layers = controllerLayers;
                EditorUtility.SetDirty(controller);
                fixedControllers.Add(controller);
                report.Add($"{descriptor.name} → {controller.name}（首层已补 HandsOnly）");
            }
            EditorUtility.SetDirty(descriptor);
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        string summary = $"扫描 {descriptors.Length} 个 Descriptor，修复 {fixedControllers.Count} 个控制器。";
        if (report.Count > 0) summary += "\n\n" + string.Join("\n", report);
        summary += $"\n\n跳过：已有 Mask {skippedHasMask} 个、默认空层 {skippedDefault} 个、无控制器 {skippedEmpty} 个。";

        EditorUtility.DisplayDialog(fixedControllers.Count > 0 ? "修复完成" : "无需修复", summary, "确定");
        Debug.Log("[ShapeKeyToggleGenerator] " + summary);
    }

    // 优先按 SDK 内置 GUID 加载，失败再按兜底路径加载
    private static AvatarMask LoadHandsOnlyMask()
    {
        string path = AssetDatabase.GUIDToAssetPath(HandsOnlyGuid);
        if (!string.IsNullOrEmpty(path))
        {
            var mask = AssetDatabase.LoadAssetAtPath<AvatarMask>(path);
            if (mask != null) return mask;
        }
        return AssetDatabase.LoadAssetAtPath<AvatarMask>(HandsOnlyFallbackPath);
    }
}
