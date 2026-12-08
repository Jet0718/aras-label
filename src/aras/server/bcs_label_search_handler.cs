// =====================================================================
// Aras Innovator R36 Server Method: bcs_label_search_handler
// 掛載事件: 目標 ItemType (例如 Part) 的 onBeforeGet 事件
// 程式語言: C# (.NET Framework / .NET Core)
// 語法規範: 符合 Aras Innovator Method Wrapper 機制
//           (直接作為方法體編譯，無需 namespace、using 與 class 外層宣告)
// 運作邏輯:
//   1. 攔截查詢請求中所有針對 labels 欄位的搜尋條件：
//      - 支援頂層 <labels> 節點 (例如 "緊急處理, 設計審查" 或 "緊急處理 | VIP重點")。
//      - 支援 Aras Simple Search 原生預先拆解之巢狀節點 (例如 <or><labels>緊急處理</labels><labels>VIP重點</labels></or>)。
//   2. 透過安全記憶體快取查詢 bcs_label_tags 目錄 (支援全語系 xml:lang 與雙重查詢防護)。
//   3. 高精度將多語系標籤對齊轉換為唯一鍵值 (name)，依分隔符號自動展開為 <or> (含 |) 或 <and> (預設) 之 JSON LIKE 匹配。
// =====================================================================

Innovator inn = this.getInnovator();
const string targetPropertyName = "labels";
const string tagItemType = "bcs_label_tags";
const string parentItemType = "bcs_label";

try
{
    if (this.node == null)
    {
        return this;
    }

    // 1. 收集所有針對 labels 欄位的查詢節點 (同時相容頂層 <labels> 與巢狀於 <or>/<and> 內之 <labels>)
    System.Xml.XmlNodeList matchedNodes = this.node.SelectNodes(".//" + targetPropertyName);
    if (matchedNodes == null || matchedNodes.Count == 0)
    {
        return this; // 無標籤查詢條件，直接放行原生查詢
    }

    // 複製為獨立清單並過濾空值或 is_null 特殊條件，避免修改 DOM 時影響 XmlNodeList 疊代
    List<System.Xml.XmlElement> labelElements = new List<System.Xml.XmlElement>();
    foreach (System.Xml.XmlNode n in matchedNodes)
    {
        System.Xml.XmlElement elem = n as System.Xml.XmlElement;
        if (elem == null || elem.ParentNode == null) continue;
        if (elem.GetAttribute("is_null") == "1") continue;

        string textVal = (elem.InnerText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(textVal)) continue;

        labelElements.Add(elem);
    }

    if (labelElements.Count == 0)
    {
        return this;
    }

    // 2. 雙重安全讀取 bcs_label_tags 目錄中所有標籤 (記憶體快取比對，避開 SQL 表名與多語系欄位問題)
    // 優先以 bcs_label_tags 直接查詢，並帶入 language="*" 獲取所有語系
    Item catalogQuery = inn.newItem(tagItemType, "get");
    catalogQuery.setAttribute("select", "name,label");
    catalogQuery.setAttribute("language", "*");
    Item catalogResult = catalogQuery.apply();

    // 若直接查詢因權限或關聯約束查無結果，自動透過父表 bcs_label 補查 (不鎖死 Part_Labels 單一名稱)
    if (catalogResult.isError() || catalogResult.getItemCount() == 0)
    {
        Item parentQuery = inn.newItem(parentItemType, "get");
        parentQuery.setAttribute("select", "name");
        Item relQuery = inn.newItem(tagItemType, "get");
        relQuery.setAttribute("select", "name,label");
        relQuery.setAttribute("language", "*");
        parentQuery.addRelationship(relQuery);
        Item parentRes = parentQuery.apply();
        if (!parentRes.isError() && parentRes.getItemCount() > 0)
        {
            catalogResult = parentRes.getRelationships(tagItemType);
        }
    }

    // 提取所有候選標籤之代碼 (Key) 與所有多語系文字 (Labels: 繁中 zt/zh-TW, 簡中 zh-CN, 英文 en 等)
    List<Tuple<string, string>> availableCatalogTags = new List<Tuple<string, string>>();
    if (!catalogResult.isError() && catalogResult.getItemCount() > 0)
    {
        for (int i = 0; i < catalogResult.getItemCount(); i++)
        {
            Item t = catalogResult.getItemByIndex(i);
            string n = t.getProperty("name", string.Empty);
            if (string.IsNullOrEmpty(n)) continue;

            // 加入代碼自身作為比對
            availableCatalogTags.Add(new Tuple<string, string>(n, n));

            // 加入預設 label
            string defaultLabel = t.getProperty("label", string.Empty);
            if (!string.IsNullOrEmpty(defaultLabel) && !string.Equals(defaultLabel, n, StringComparison.OrdinalIgnoreCase))
            {
                availableCatalogTags.Add(new Tuple<string, string>(n, defaultLabel));
            }

            // 深入 XML 節點取出所有多語系 label 節點 (zt, zh-TW, zh-CN, en 等)
            if (t.node != null)
            {
                System.Xml.XmlNodeList labelNodes = t.node.SelectNodes("*[local-name()='label']");
                if (labelNodes != null)
                {
                    foreach (System.Xml.XmlNode lblNode in labelNodes)
                    {
                        string txt = (lblNode.InnerText ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(txt) && !string.Equals(txt, defaultLabel, StringComparison.OrdinalIgnoreCase))
                        {
                            availableCatalogTags.Add(new Tuple<string, string>(n, txt));
                        }
                    }
                }
            }
        }
    }

    // 3. 定義單一關鍵字解析邏輯：優先精確比對目錄，其次部分比對，最後回退原字串
    char[] splitSeparators = new char[] { ',', ';', '，', '；', '|', '｜' };
    System.Xml.XmlDocument doc = this.node.OwnerDocument;

    foreach (System.Xml.XmlElement labelElem in labelElements)
    {
        string rawCriteria = labelElem.InnerText ?? string.Empty;
        string clean = rawCriteria.Trim().Trim('*', '%', ' ');
        if (string.IsNullOrEmpty(clean))
        {
            continue;
        }

        // 偵測該節點字串是否採用 OR 邏輯 (含半形 | 或全形 ｜)
        bool isOrMode = rawCriteria.IndexOf('|') >= 0 || rawCriteria.IndexOf('｜') >= 0;

        string[] rawParts = clean.Split(splitSeparators, StringSplitOptions.RemoveEmptyEntries);
        List<string> searchTerms = new List<string>();
        foreach (string part in rawParts)
        {
            string term = part.Trim().Trim('*', '%', ' ');
            if (!string.IsNullOrEmpty(term) && !searchTerms.Contains(term, StringComparer.OrdinalIgnoreCase))
            {
                searchTerms.Add(term);
            }
        }

        if (searchTerms.Count == 0)
        {
            continue;
        }

        // 高精度對齊標籤鍵值 (Key)，區分目錄鍵值與自訂文字
        List<string> resolvedKeys = new List<string>();
        List<bool> isCatalogKeys = new List<bool>();

        foreach (string rawTerm in searchTerms)
        {
            string term = rawTerm.Replace("'", "''"); // 安全轉義單引號
            bool matched = false;

            // 優先嘗試精確比對目錄中的 name 或多語系 label (大小寫無關)
            foreach (var catTag in availableCatalogTags)
            {
                if (string.Equals(catTag.Item1, term, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(catTag.Item2, term, StringComparison.OrdinalIgnoreCase))
                {
                    if (!resolvedKeys.Contains(catTag.Item1, StringComparer.OrdinalIgnoreCase))
                    {
                        resolvedKeys.Add(catTag.Item1);
                        isCatalogKeys.Add(true);
                    }
                    matched = true;
                    break;
                }
            }

            // 若無完全相符，嘗試部分包含比對
            if (!matched)
            {
                foreach (var catTag in availableCatalogTags)
                {
                    if ((!string.IsNullOrEmpty(catTag.Item2) && catTag.Item2.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        catTag.Item1.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (!resolvedKeys.Contains(catTag.Item1, StringComparer.OrdinalIgnoreCase))
                        {
                            resolvedKeys.Add(catTag.Item1);
                            isCatalogKeys.Add(true);
                        }
                        matched = true;
                        break;
                    }
                }
            }

            // 若仍未在目錄找到，直接以使用者輸入字串作為文字匹配依據
            if (!matched && !resolvedKeys.Contains(term, StringComparer.OrdinalIgnoreCase))
            {
                resolvedKeys.Add(term);
                isCatalogKeys.Add(false);
            }
        }

        if (resolvedKeys.Count == 0)
        {
            continue;
        }

        // 4. 動態重寫查詢條件：
        //    - 單一鍵值：直接就地改寫原 <labels> 節點 (完美保留外層既有的 <or> / <and> 結構)
        //    - 多個鍵值：依 isOrMode 展開為 <or> 或 <and> 區塊並原地替換該節點
        if (resolvedKeys.Count == 1)
        {
            string key = resolvedKeys[0];
            bool isCatalog = isCatalogKeys[0];
            string pattern = isCatalog ? $"%\"{key}\"%" : $"%{key}%";
            labelElem.SetAttribute("condition", "like");
            labelElem.InnerText = pattern;
        }
        else
        {
            string blockTagName = isOrMode ? "or" : "and";
            System.Xml.XmlElement logicBlock = doc.CreateElement(blockTagName);

            for (int i = 0; i < resolvedKeys.Count; i++)
            {
                string key = resolvedKeys[i];
                bool isCatalog = isCatalogKeys[i];
                string pattern = isCatalog ? $"%\"{key}\"%" : $"%{key}%";

                System.Xml.XmlElement condElem = doc.CreateElement(targetPropertyName);
                condElem.SetAttribute("condition", "like");
                condElem.InnerText = pattern;
                logicBlock.AppendChild(condElem);
            }

            labelElem.ParentNode.ReplaceChild(logicBlock, labelElem);
        }
    }

    return this;
}
catch (Exception ex)
{
    // 發生非預期例外時，記錄錯誤並安全回退，避免中斷正常搜尋流程
    return inn.newError($"[bcs_label_search_handler] 查詢條件解析失敗: {ex.Message}");
}
