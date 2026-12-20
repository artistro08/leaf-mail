#include "el_div.h"
#include "document.h"

litehtml::el_div::el_div(const document::ptr& doc) :
    html_tag(doc)
{
}

void litehtml::el_div::parse_attributes()
{
    const char* str = get_attr("align");
    if(str)
    {
        add_attr_property(_text_align_, str); // Leaf Mail patch
    }
    html_tag::parse_attributes();
}
