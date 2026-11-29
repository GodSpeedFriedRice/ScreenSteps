<%@ Page Language="C#" AutoEventWireup="true" CodeBehind="Search.aspx.cs" Inherits="Demo.Web.Search" MasterPageFile="~/Site.master" %>
<%@ Register Src="~/Badge.ascx" TagPrefix="demo" TagName="Badge" %>
<%@ MasterType VirtualPath="~/Site.master" %>
<!-- このコメントもTXTには残す。code行数からは除外する。 -->
<asp:Content ID="Main" ContentPlaceHolderID="Main" runat="server">
    <style>.name { color: navy; }</style>
    <link rel="stylesheet" href="Content/site.css" />
    <asp:Button ID="SearchButton" runat="server" OnClick="Search_Click" Text="検索" />
    <asp:Label ID="Status" runat="server" />
    <asp:Repeater ID="Rows" runat="server"><ItemTemplate><%# Eval("Name") %></ItemTemplate></asp:Repeater>
    <demo:Badge ID="Badge" runat="server" />
</asp:Content>
