using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using System;

namespace EnemyListDebuffs.StatusNode
{
    public unsafe class StatusNodeManager : IDisposable
    {
        private EnemyListDebuffsPlugin _plugin;

        // 只拿來比對「是不是建立節點時那個視窗實例」，永不解參考。
        private nint _builtOn;

        // 建節點擲過例外的視窗實例（只比值）：同一個實例不再重試，換新實例才再試。
        private nint _buildFailedOn;

        private bool _reportedRowsNotFound;

        private const AtkUldManagerResourceFlag UldReady = AtkUldManagerResourceFlag.Initialized | AtkUldManagerResourceFlag.ArraysAllocated;
        private const int MaxSiblingWalk = 256;

        private StatusNodeGroup[] NodeGroups;

        private ExcelSheet<Status> StatusSheet;

        private static uint StartingNodeId = 50000;

        public bool Built { get; private set; }

        internal StatusNodeManager(EnemyListDebuffsPlugin p)
        {
            _plugin = p; 

            NodeGroups = new StatusNodeGroup[AddonEnemyList.MaxEnemyCount];

            StatusSheet = _plugin.DataManager.GetExcelSheet<Status>();
        }

        public void Dispose()
        {
            if (!Built)
                return;

            DestroyNodes(_plugin.GameGui.GetAddonByName<AddonEnemyList>(AddonEnemyListHooks.AddonName));
        }

        public bool IsBuiltOn(AddonEnemyList* addon) => Built && addon != null && (nint)addon == _builtOn;

        // 節點所在的視窗已經不在（或換了實例）：不解參考、不釋放（父／兄弟指標可能指向已釋放記憶體），寧可漏一點記憶體。
        public void ForgetNodes(string reason)
        {
            var dropped = 0;
            for (var i = 0; i < NodeGroups.Length; i++)
            {
                if (NodeGroups[i] != null)
                    dropped++;
                NodeGroups[i] = null;
            }

            if (dropped > 0)
                _plugin.PluginLog.Information($"EnemyListDebuffs：{reason}，舊的 {dropped} 組弱化狀態節點不再使用（不釋放，避免碰到已釋放的視窗）。");

            _builtOn = 0;
            Built = false;
        }

        public void ForEachGroup(Action<StatusNodeGroup> func)
        {
            foreach(var group in NodeGroups)
                if (group != null)
                    func(group);
        }

        public void ForEachNode(Action<StatusNode> func)
        {
            foreach (var group in NodeGroups)
                if (group != null)
                    group.ForEachNode(func);
        }

        public void SetGroupVisibility(int index, bool enable, bool setChildren = false)
        {
            var group = NodeGroups[index];

            if (group == null)
                return;

            group.SetVisibility(enable, setChildren);
        }

        public void SetStatus(int groupIndex, int statusIndex, int id, int timer)
        {
            var group = NodeGroups[groupIndex];

            if (group == null)
                return;

            var row = StatusSheet.GetRow((uint) id);
            
            group.SetStatus(statusIndex, row.Icon, timer);
        }

        public void HideUnusedStatus(int groupIndex, int statusCount)
        {
            var group = NodeGroups[groupIndex];

            if (group == null)
                return;

            group.HideUnusedStatus(statusCount);
        }

        public void SetDepthPriority(int groupIndex, bool enable)
        {
            var group = NodeGroups[groupIndex];

            if (group == null)
                return;

            group.RootNode->SetUseDepthBasedPriority(enable);

            group.ForEachNode(node =>
            {
                node.RootNode->SetUseDepthBasedPriority(enable);
                node.DurationNode->AtkResNode.SetUseDepthBasedPriority(enable);
                node.IconNode->AtkResNode.SetUseDepthBasedPriority(enable);
            });
        }

        public void LoadConfig()
        {
            ForEachNode(node => node.LoadConfig());
            ForEachGroup(group => group.LoadConfig());
        }

        public bool BuildNodes(AddonEnemyList* enemyListAddon)
        {
            if (enemyListAddon == null) return false;
            if (IsBuiltOn(enemyListAddon)) return true;
            if (Built) ForgetNodes("重建節點時視窗實例已不同");
            if ((nint)enemyListAddon == _buildFailedOn) return false;

            // 先找齊 8 列的按鈕元件與兄弟串尾端，缺一列就整組不建（下次 PreDraw 再試）。
            var buttons = stackalloc nint[AddonEnemyList.MaxEnemyCount];
            var lastChildren = stackalloc nint[AddonEnemyList.MaxEnemyCount];
            for (var i = 0; i < AddonEnemyList.MaxEnemyCount; i++)
            {
                var button = FindRowButton(&enemyListAddon->AtkUnitBase, i);
                var lastChild = button == null ? null : LastSibling(button->UldManager.RootNode);
                if (lastChild == null)
                {
                    ReportRowsNotFound(i);
                    return false;
                }

                buttons[i] = (nint)button;
                lastChildren[i] = (nint)lastChild;
            }

            // 先記實例、每組先記進陣列再接串：中途擲例外時 DestroyNodes 才拆得回已接上的組。
            _builtOn = (nint)enemyListAddon;
            Built = true;
            try
            {
                for (var i = 0; i < AddonEnemyList.MaxEnemyCount; i++)
                {
                    var button = (AtkComponentBase*)buttons[i];
                    var lastChild = (AtkResNode*)lastChildren[i];

                    var nodeGroup = new StatusNodeGroup(_plugin);
                    if (!nodeGroup.BuildNodes(StartingNodeId))
                    {
                        DestroyNodes(enemyListAddon);
                        return false;
                    }

                    NodeGroups[i] = nodeGroup;
                    lastChild->PrevSiblingNode = nodeGroup.RootNode;
                    nodeGroup.RootNode->NextSiblingNode = lastChild;
                    nodeGroup.RootNode->ParentNode = button->UldManager.RootNode;

                    button->UldManager.UpdateDrawNodeList();
                }
            }
            catch (Exception ex)
            {
                _buildFailedOn = (nint)enemyListAddon;
                try
                {
                    DestroyNodes(enemyListAddon);
                }
                catch (Exception)
                {
                    ForgetNodes("建立節點失敗後無法拆除");
                }

                _plugin.PluginLog.Error(ex, "EnemyListDebuffs：建立弱化狀態節點失敗，這個敵對列表視窗先不顯示（下次換新的視窗再試）。");
                return false;
            }

            return true;
        }

        public void DestroyNodes(AddonEnemyList* enemyListAddon)
        {
            if (!Built) return;
            if (!IsBuiltOn(enemyListAddon))
            {
                ForgetNodes("敵對列表視窗已不是建立節點時那一個");
                return;
            }

            for (var i = 0; i < AddonEnemyList.MaxEnemyCount; i++)
            {
                var buttonComponent = FindRowButton(&enemyListAddon->AtkUnitBase, i);

                // 找不到那一列＝視窗樹已不是建立時的樣子：不拆串、不釋放（鄰居指標可能已失效），只放棄追蹤。
                if (buttonComponent == null)
                {
                    NodeGroups[i] = null;
                    continue;
                }

                if (NodeGroups[i] != null)
                {
                    if (Unlink(buttonComponent, NodeGroups[i].RootNode))
                        NodeGroups[i].DestroyNodes();
                    else
                        _plugin.PluginLog.Information($"EnemyListDebuffs：第 {i + 1} 格的弱化狀態節點已不在原本的節點串上，不釋放、只放棄追蹤。");
                }
                NodeGroups[i] = null;

                buttonComponent->UldManager.UpdateDrawNodeList();
            }

            _builtOn = 0;
            Built = false;
        }

        private void ReportRowsNotFound(int row)
        {
            if (_reportedRowsNotFound)
                return;

            _reportedRowsNotFound = true;
            _plugin.PluginLog.Information($"EnemyListDebuffs：敵對列表第 {row + 1} 列的按鈕元件找不到或版面不符（可能是遊戲改版），先不顯示弱化狀態；之後找得到會自動恢復。");
        }

        // 第 row 列的按鈕元件，查法同遊戲 _EnemyList 的 OnSetup：NodeList 裡節點編號 2（第 0 列）／20000+row 的元件節點，
        // 元件型別要是遊戲 GetAsAtkComponentButton 收的按鈕類。只讀 AtkUnitBase／節點／元件的基底欄位、不碰
        // AddonEnemyList 的衍生欄位：衍生欄位位移改版對不上時解參考＝攔不到的 AVE，這裡對不上只會找不到而停用。
        private static AtkComponentBase* FindRowButton(AtkUnitBase* addon, int row)
        {
            var uld = &addon->UldManager;
            if (uld->NodeList == null)
                return null;

            var nodeId = row == 0 ? 2u : 20000u + (uint)row;
            for (var k = 0; k < uld->NodeListCount; k++)
            {
                var node = uld->NodeList[k];
                if (node == null || node->NodeId != nodeId)
                    continue;

                if ((ushort)node->Type < 1000)
                    return null;

                var component = ((AtkComponentNode*)node)->Component;
                if (component == null)
                    return null;

                var componentUld = &component->UldManager;
                if ((componentUld->ResourceFlags & UldReady) != UldReady
                    || componentUld->BaseType != AtkUldManagerBaseType.Component
                    || componentUld->Objects == null)
                    return null;

                return ((AtkUldComponentInfo*)componentUld->Objects)->ComponentType switch
                {
                    ComponentType.Button or ComponentType.CheckBox or ComponentType.RadioButton
                        or ComponentType.Tab or ComponentType.ListItemRenderer => component,
                    _ => null,
                };
            }

            return null;
        }

        private static AtkResNode* LastSibling(AtkResNode* node)
        {
            for (var guard = 0; node != null && guard < MaxSiblingWalk; guard++)
            {
                if (node->PrevSiblingNode == null)
                    return node;
                node = node->PrevSiblingNode;
            }

            return null;
        }

        // 從元件根節點的兄弟串裡找到我方節點才拆；找不到就不碰我方節點記下的鄰居指標（可能已失效）。
        private static bool Unlink(AtkComponentBase* buttonComponent, AtkResNode* ours)
        {
            if (ours == null)
                return false;

            var node = buttonComponent->UldManager.RootNode;
            for (var guard = 0; node != null && guard < MaxSiblingWalk; guard++)
            {
                if (node->PrevSiblingNode == ours)
                {
                    var after = ours->PrevSiblingNode;
                    node->PrevSiblingNode = after;
                    if (after != null)
                        after->NextSiblingNode = node;
                    return true;
                }

                node = node->PrevSiblingNode;
            }

            return false;
        }
    }
}
