#include "el_tr.h"
#include "document.h"

litehtml::el_tr::el_tr(const std::shared_ptr<document>& doc) :
    html_tag(doc)
{
}

void litehtml::el_tr::parse_attributes()
{
    // https://html.spec.whatwg.org/multipage/rendering.html#tables-2:attr-tr-height
    const char* str = get_attr("height");
    if(str)
    {
        map_to_dimension_property(_height_, str);
    }

    str = get_attr("align");
    if(str)
    {
        add_attr_property(_text_align_, str); // Leaf Mail patch
    }
    str = get_attr("valign");
    if(str)
    {
        add_attr_property(_vertical_align_, str); // Leaf Mail patch
    }
    str = get_attr("bgcolor");
    if(str)
    {
        add_attr_property(_background_color_, str, get_document()->container()); // Leaf Mail patch
    }
    html_tag::parse_attributes();
}
