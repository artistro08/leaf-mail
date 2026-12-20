#include "el_font.h"
#include "document.h"

litehtml::el_font::el_font(const std::shared_ptr<document>& doc) :
    html_tag(doc)
{
}

void litehtml::el_font::parse_attributes()
{
    const char* str = get_attr("color");
    if(str)
    {
        add_attr_property(_color_, str, get_document()->container()); // Leaf Mail patch
    }

    str = get_attr("face");
    if(str)
    {
        add_attr_property(_font_family_, str); // Leaf Mail patch
    }

    str = get_attr("size");
    if(str)
    {
        int sz = atoi(str);
        if(*str == '+' || *str == '-')
        {
            sz = 3 + sz; // relative size
        }

        if(sz <= 1)
        {
            add_attr_property(_font_size_, "x-small"); // Leaf Mail patch
        } else if(sz >= 6)
        {
            add_attr_property(_font_size_, "xx-large"); // Leaf Mail patch
        } else
        {
            switch(sz)
            {
            case 2:
                add_attr_property(_font_size_, "small"); // Leaf Mail patch
                break;
            case 3:
                add_attr_property(_font_size_, "medium"); // Leaf Mail patch
                break;
            case 4:
                add_attr_property(_font_size_, "large"); // Leaf Mail patch
                break;
            case 5:
                add_attr_property(_font_size_, "x-large"); // Leaf Mail patch
                break;
            }
        }
    }

    html_tag::parse_attributes();
}
