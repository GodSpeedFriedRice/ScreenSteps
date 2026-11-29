<%@ Page Language="C#" AutoEventWireup="true" %>
<%@ Import Namespace="Demo.Business" %>
<script runat="server">
    /// <summary>ASPX内のサーバーコード。</summary>
    protected void Page_Load(object sender, System.EventArgs e) { var title = Demo.Business.MasterHelper.Title(); }
    public string GetLabel() { return MasterHelper.Title(); }
</script>
<html><body><%= GetLabel() %></body></html>
